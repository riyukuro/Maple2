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
        agentPolys?.Clear();
        closedPolys = null;
        agentParts = null;
        agentPartCount = 0;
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

    // Trigger agents (set_agent): an agent that is on closes the navmesh under its tool cube, one block (BlockSize *
    // Scale) across, from its base to its top. Tria Battlefield (52000068) joins the demons' side to the guards' side
    // only through the corridor agents 8000-8004 stand in; tria_seige turns them on when the armies spawn and off at the
    // end of the cutscene, and retail had no npc enter battle before that (all did within 1.3 s after). The navmesh is
    // shared by every field of the map (MeshCache), so what is closed is kept here, per field, never as poly flags.
    // A poly is closed when its centre lies in an agent's box. One field thread asks.
    private Dictionary<int, (Vector3 Position, float Scale)>? agentsOn;
    private Dictionary<int, long[]>? agentPolys;
    private HashSet<long>? closedPolys;
    private Dictionary<long, int>? agentParts;
    private int agentPartCount;

    // The map's agents as the map data places them (Ms2TriggerAgent.Enabled), before a trigger sets one. Only the
    // navmesh starts so: the agents' trigger objects start off as before, so what the clients are sent is unchanged.
    public void StartAgents(IEnumerable<Ms2TriggerAgent> agents) {
        foreach (Ms2TriggerAgent agent in agents) {
            SetAgent(agent.TriggerId, agent.Position, agent.Scale, agent.Enabled);
        }
    }

    public void SetAgent(int agentId, Vector3? position, float scale, bool on) {
        if (position is not { } at) {
            return;
        }
        agentsOn ??= new Dictionary<int, (Vector3 Position, float Scale)>();
        if (on) {
            if (agentsOn.TryGetValue(agentId, out (Vector3 Position, float Scale) was) && was == (at, scale)) {
                return;
            }
            agentsOn[agentId] = (at, scale);
            agentPolys?.Remove(agentId);
        } else if (!agentsOn.Remove(agentId)) {
            return;
        }
        closedPolys = null;
        agentParts = null;
        agentPartCount = 0;
    }

    public bool AgentsOn => agentsOn is { Count: > 0 };

    // True when a walk joins the two polys with no agent on, and none does around the agents that are on.
    public bool AgentsCutOff(long fromRef, long toRef) {
        if (!AgentsOn || fromRef == toRef || fromRef == 0 || toRef == 0 || navMesh is null) {
            return false;
        }
        if (WayBackPart(fromRef, false) != WayBackPart(toRef, false)) {
            return false;
        }
        return AgentPart(fromRef) != AgentPart(toRef);
    }

    // The same between two npc standing places (a player's is taken as an npc's on its floor): false when either is
    // off the mesh.
    public bool AgentsCutOff(Vector3 fromNpc, Vector3 toNpc) {
        if (!AgentsOn || navMesh is null) {
            return false;
        }
        DtNavMeshQuery query = Crowd.GetNavMeshQuery();
        IDtQueryFilter filter = Crowd.GetFilter(0);
        if (query.FindNearestPoly(MeshPoint(fromNpc), AgentNavigation.NearestPolyExtents, filter, out long fromRef, out _, out _).Failed()
            || query.FindNearestPoly(MeshPoint(toNpc), AgentNavigation.NearestPolyExtents, filter, out long toRef, out _, out _).Failed()) {
            return false;
        }
        return AgentsCutOff(fromRef, toRef);
    }

    private HashSet<long> ClosedPolys() {
        if (closedPolys is not null) {
            return closedPolys;
        }
        var closed = new HashSet<long>();
        agentPolys ??= new Dictionary<int, long[]>();
        foreach ((int agentId, (Vector3 position, float scale)) in agentsOn!) {
            if (!agentPolys.TryGetValue(agentId, out long[]? polys)) {
                polys = PolysInBox(navMesh!, position, Constant.BlockSize * scale);
                agentPolys[agentId] = polys;
            }
            closed.UnionWith(polys);
        }
        return closedPolys = closed;
    }

    // The polys whose centre lies in the cube of the given size standing on the given base point.
    internal static long[] PolysInBox(DtNavMesh mesh, Vector3 basePoint, float size) {
        float half = size / 2;
        var polys = new List<long>();
        for (int t = 0; t < mesh.GetMaxTiles(); t++) {
            DtMeshTile tile = mesh.GetTile(t);
            if (tile?.data?.header is null) {
                continue;
            }
            long baseRef = mesh.GetPolyRefBase(tile);
            for (int p = 0; p < tile.data.header.polyCount; p++) {
                DtPoly poly = tile.data.polys[p];
                if (poly.GetPolyType() != DtPolyTypes.DT_POLYTYPE_GROUND || poly.vertCount == 0) {
                    continue;
                }
                float x = 0, y = 0, z = 0;
                for (int v = 0; v < poly.vertCount; v++) {
                    int at = poly.verts[v] * 3;
                    x += tile.data.verts[at];
                    y += tile.data.verts[at + 1];
                    z += tile.data.verts[at + 2];
                }
                Vector3 centre = DotRecastHelper.FromNavMeshSpace(new RcVec3f(x / poly.vertCount, y / poly.vertCount, z / poly.vertCount));
                if (Math.Abs(centre.X - basePoint.X) <= half && Math.Abs(centre.Y - basePoint.Y) <= half
                    && centre.Z >= basePoint.Z - half && centre.Z <= basePoint.Z + size + half) {
                    polys.Add(baseRef | (long) p);
                }
            }
        }
        return polys.ToArray();
    }

    // The walk part of a poly around the closed polys (as WayBackPart under the walk filter); a closed poly is a part
    // of its own. Labelled once per part; the labels go when an agent turns on or off.
    private int AgentPart(long polyRef) {
        HashSet<long> closed = ClosedPolys();
        Dictionary<long, int> labels = agentParts ??= new Dictionary<long, int>();
        if (labels.TryGetValue(polyRef, out int part)) {
            return part;
        }
        part = ++agentPartCount;
        labels[polyRef] = part;
        IDtQueryFilter filter = walkPartFilter ??= WalkFilter();
        if (closed.Contains(polyRef) || navMesh!.GetTileAndPolyByRef(polyRef, out DtMeshTile startTile, out DtPoly startPoly).Failed()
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
                if (next == 0 || labels.ContainsKey(next) || closed.Contains(next)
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

    public void Dispose() {

    }
}
