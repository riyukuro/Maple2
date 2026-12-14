using System.Collections.Concurrent;
using System.Numerics;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Crowd;
using DotRecast.Detour.Io;
using DotRecast.Recast.Toolset;
using DotRecast.Recast.Toolset.Builder;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model;
using Maple2.Tools.DotRecast;
using Serilog;

namespace Maple2.Server.Game.Manager.Field;

public sealed class Navigation : IDisposable {
    private static readonly ILogger Logger = Log.Logger.ForContext<Navigation>();

    private static readonly ConcurrentDictionary<(string Name, bool HasCollision), Lazy<DtNavMesh>> MeshCache = new();

    public readonly string Name;
    private DtNavMesh? navMesh;
    public DtCrowd Crowd { get; private set; } = null!;
    private readonly DtCrowdAgentConfig crowdAgentConfig = new DtCrowdAgentConfig();

    internal DtNavMesh? NavMesh => navMesh;

    // Filter 0 (Crowd.GetFilter(0)): walkable ground only, excluding 1-block off-mesh jump links so nearest-poly
    // lookups, friendly npcs, spawn spread, breakable drops and patrols behave unchanged.
    public static DtQueryDefaultFilter WalkFilter() => new(
        SampleAreaModifications.SAMPLE_POLYFLAGS_ALL & ~SampleAreaModifications.SAMPLE_POLYFLAGS_JUMP,
        SampleAreaModifications.SAMPLE_POLYFLAGS_DISABLED | SampleAreaModifications.SAMPLE_POLYFLAGS_JUMP,
        [1f, 10f, 1f, 1f, 2f, NavMeshStepLinks.JumpAreaCost]);

    // Filter that allows crossing 1-block step jump links (used by combat mobs chasing/returning over stacked blocks).
    public static DtQueryDefaultFilter JumpFilter() => new(
        SampleAreaModifications.SAMPLE_POLYFLAGS_ALL,
        SampleAreaModifications.SAMPLE_POLYFLAGS_DISABLED,
        [1f, 10f, 1f, 1f, 2f, NavMeshStepLinks.JumpAreaCost]);

    private IDtQueryFilter? stepJumpFilter;
    public IDtQueryFilter StepJumpFilter => stepJumpFilter ??= JumpFilter();

    public Navigation(string name) {
        Name = name;
    }

    internal Navigation(DtNavMesh mesh, FieldCollision? collision = null) {
        Name = string.Empty;
        navMesh = mesh;
        EnableStepLinks(collision);
    }

    private static DtCrowd CreateCrowd(DtNavMesh mesh) =>
        new(new DtCrowdConfig(maxAgentRadius: 0.3f), mesh, __ => WalkFilter());

    // Builds and caches the augmented navmesh once per (xblock name, hasCollision) using single-flight Lazy
    // initialization so concurrent field instances share one build and one immutable DtNavMesh.
    internal static DtNavMesh GetOrBuildCached(string name, FieldCollision? collision, Func<DtNavMesh> loadRaw) {
        FieldCollision? activeCollision = collision is { IsEmpty: false } ? collision : null;
        var key = (name, activeCollision != null);
        Lazy<DtNavMesh> entry = MeshCache.GetOrAdd(key, _ => new Lazy<DtNavMesh>(() => {
            DtNavMesh raw = loadRaw();
            return NavMeshStepLinks.Build(raw, activeCollision, NpcGround.Lift(raw));
        }, LazyThreadSafetyMode.ExecutionAndPublication));
        try {
            return entry.Value;
        } catch {
            MeshCache.TryRemove(new KeyValuePair<(string, bool), Lazy<DtNavMesh>>(key, entry));
            throw;
        }
    }

    // Attaches the map's world collision and resolves the augmented navmesh (cached once per map xblock)
    // before any crowd agents are added.
    public void EnableStepLinks(FieldCollision? collision) {
        Collision = collision is { IsEmpty: false } ? collision : null;
        DtNavMesh resolved;
        if (!string.IsNullOrEmpty(Name)) {
            resolved = GetOrBuildCached(Name, Collision, () => LoadNavMesh(Name));
        } else {
            DtNavMesh source = navMesh ?? throw new InvalidOperationException("Navigation has no navmesh loaded.");
            resolved = NavMeshStepLinks.Build(source, Collision, NpcGround.Lift(source));
        }
        navMesh = resolved;
        ResetMesh();
    }

    // Swaps in a navmesh built while the field runs (RuntimeNavMesh: a design lab room's Start) with the collision it
    // was built from. Every agent of the old crowd is gone: the caller gives its npcs agents on the new crowd
    // (FieldManager.UseNavMesh). The island and way-back labels belong to the old mesh and start again.
    public void Use(DtNavMesh mesh, FieldCollision? collision) {
        Collision = collision is { IsEmpty: false } ? collision : null;
        navMesh = mesh;
        ResetMesh();
    }

    private void ResetMesh() {
        Crowd = CreateCrowd(navMesh!);
        lift = null;
        islands = null;
        islandCount = 0;
        walkParts = null;
        stepParts = null;
        walkPartCount = 0;
        stepPartCount = 0;
    }

    private static string MeshPath(string name) {
        return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Navmeshes", $"{name}.navmesh");
    }

    // Whether the map's navmesh file is there. A field cannot be made without it.
    public static bool Exists(string name) {
        return File.Exists(MeshPath(name));
    }

    private static DtNavMesh LoadNavMesh(string name) {
        FileStream fs = new FileStream(MeshPath(name), FileMode.Open, FileAccess.Read);
        BinaryReader br = new BinaryReader(fs);
        DtMeshSetReader reader = new DtMeshSetReader();

        DtNavMesh dtNavMesh = reader.Read(br, DotRecastHelper.VERTS_PER_POLY);
        br.Close();
        fs.Close();
        return dtNavMesh;
    }

    public AgentNavigation ForAgent(FieldNpc npc, DtCrowdAgent agent) {
        return new AgentNavigation(npc, agent, Crowd, this);
    }

    // The navmesh's lift over the block tops (NpcGround.Lift), taken once from the loaded navmesh.
    private float? lift;
    public float Lift => lift ??= NpcGround.Lift(navMesh!);

    // The map's world collision (blocks, boxes, mesh floors and walls), shared by every field of the map; null or empty
    // when the map data has none, and heights then come from the navmesh alone.
    public FieldCollision? Collision { get; set; }

    // Where an npc stands on the navmesh point: one under the floor below it (NpcGround.MeshFloor), else, with no
    // collision there, the height guessed back from the navmesh (NpcGround.Stand).
    public Vector3 NpcPosition(RcVec3f point) {
        Vector3 position = DotRecastHelper.FromNavMeshSpace(point);
        if (Collision?.GroundAt(position.X, position.Y, position.Z, NpcGround.MeshReachUp, NpcGround.MeshReachDown) is float floor) {
            return position with { Z = floor - NpcGround.Depth };
        }
        return position with { Z = NpcGround.Stand(position.Z, Lift) };
    }

    // The navmesh point of an npc's standing position, for queries (NpcGround.MeshHeight).
    public RcVec3f MeshPoint(Vector3 npcPosition) {
        return DotRecastHelper.ToNavMeshSpace(npcPosition with { Z = NpcGround.MeshHeight(npcPosition.Z, Lift) });
    }

    public DtCrowdAgent AddAgent(NpcMetadata metadata, Vector3 origin) {
        RcNavMeshBuildSettings settings = DotRecastHelper.NavMeshBuildSettings;
        // use metadata speed instead of settings?
        DtCrowdAgentParams agentParams = CreateAgentParams(0.3f, 1.4f, settings.agentMaxAcceleration, settings.agentMaxSpeed);
        return Crowd.AddAgent(MeshPoint(origin), agentParams);
    }

    private DtCrowdAgentParams CreateAgentParams(float agentRadius, float agentHeight, float agentMaxAcceleration, float agentMaxSpeed) {
        DtCrowdAgentParams ap = new() {
            radius = agentRadius,
            height = agentHeight,
            maxAcceleration = agentMaxAcceleration,
            maxSpeed = agentMaxSpeed,
            updateFlags = crowdAgentConfig.GetUpdateFlags(),
            obstacleAvoidanceType = crowdAgentConfig.obstacleAvoidanceType,
            separationWeight = crowdAgentConfig.separationWeight,
        };
        ap.collisionQueryRange = ap.radius * 12.0f;
        ap.pathOptimizationRange = ap.radius * 30.0f;
        return ap;
    }

    // The island of a poly: polys a walker gets between over poly links (AgentNavigation.LinkedPolys) share one.
    // An island is labelled once, when one of its polys is first asked for; the labels go when the navmesh changes
    // (Use). The links are taken both ways: the maps' navmeshes have no off-mesh (one-way) connections, and the step
    // links are bidirectional. One field thread asks.
    private Dictionary<long, int>? islands;
    private int islandCount;

    public int Island(long polyRef) {
        Dictionary<long, int> labels = LazyInitializer.EnsureInitialized(ref islands);
        lock (labels) {
            if (labels.TryGetValue(polyRef, out int island)) {
                return island;
            }
            island = ++islandCount;
            foreach (long linked in AgentNavigation.LinkedPolys(navMesh!, polyRef)) {
                labels[linked] = island;
            }
            return island;
        }
    }

    // The way-back part of a poly: polys with a path between them under the walk filter (steps false) or the
    // step-jump filter (steps true) share one, so "is there a path back" is one lookup per end (AgentNavigation's
    // LedgeMove). Exact: every link is two-way (poly links, and the 1-block step links are bidirectional), and a poly
    // the filter refuses is not crossed, as in a path query. Labelled once per part, when one of its polys is first
    // asked for; the labels go when the navmesh changes (Use). One field thread asks.
    private Dictionary<long, int>? walkParts;
    private Dictionary<long, int>? stepParts;
    private int walkPartCount;
    private int stepPartCount;
    private IDtQueryFilter? walkPartFilter;

    public int WayBackPart(long polyRef, bool steps) {
        Dictionary<long, int> labels = steps ? LazyInitializer.EnsureInitialized(ref stepParts) : LazyInitializer.EnsureInitialized(ref walkParts);
        lock (labels) {
            if (labels.TryGetValue(polyRef, out int part)) {
                return part;
            }
            part = steps ? ++stepPartCount : ++walkPartCount;
            labels[polyRef] = part;
            IDtQueryFilter filter = steps ? StepJumpFilter : walkPartFilter ??= WalkFilter();
            if (navMesh!.GetTileAndPolyByRef(polyRef, out DtMeshTile startTile, out DtPoly startPoly).Failed()
                || !filter.PassFilter(polyRef, startTile, startPoly)) {
                return part;
            }
            var open = new Stack<long>();
            open.Push(polyRef);
            while (open.Count > 0) {
                if (navMesh.GetTileAndPolyByRef(open.Pop(), out DtMeshTile tile, out DtPoly poly).Failed()) {
                    continue;
                }
                for (int i = poly.firstLink; i != DtDetour.DT_NULL_LINK; i = tile.links[i].next) {
                    long next = tile.links[i].refs;
                    if (next == 0 || labels.ContainsKey(next)
                        || navMesh.GetTileAndPolyByRef(next, out DtMeshTile nextTile, out DtPoly nextPoly).Failed()
                        || !filter.PassFilter(next, nextTile, nextPoly)) {
                        continue;
                    }
                    labels[next] = part;
                    open.Push(next);
                }
            }
            return part;
        }
    }

    public void Dispose() {

    }
}
