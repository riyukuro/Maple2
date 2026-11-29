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

    public readonly string Name;
    private readonly DtNavMesh navMesh;
    private readonly DtNavMeshQuery navMeshQuery;
    public DtCrowd Crowd { get; private set; }
    private readonly DtCrowdAgentConfig crowdAgentConfig = new DtCrowdAgentConfig();

    public Navigation(string name) {
        Name = name;
        navMesh = LoadNavMesh();
        navMeshQuery = new DtNavMeshQuery(navMesh);

        Crowd = new DtCrowd(new DtCrowdConfig(maxAgentRadius: 0.3f), navMesh, __ => new DtQueryDefaultFilter(
            SampleAreaModifications.SAMPLE_POLYFLAGS_ALL,
            SampleAreaModifications.SAMPLE_POLYFLAGS_DISABLED,
            [1f, 10f, 1f, 1f, 2f, 1.5f]) // TODO: understand what actually these values are
        );
    }

    private static string MeshPath(string name) {
        return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Navmeshes", $"{name}.navmesh");
    }

    // Whether the map's navmesh file is there. A field cannot be made without it.
    public static bool Exists(string name) {
        return File.Exists(MeshPath(name));
    }

    private DtNavMesh LoadNavMesh() {
        FileStream fs = new FileStream(MeshPath(Name), FileMode.Open, FileAccess.Read);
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
    public float Lift => lift ??= NpcGround.Lift(navMesh);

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
    // The navmesh does not change, so an island is labelled once, when one of its polys is first asked for. The links
    // are taken both ways: the maps' navmeshes have no off-mesh (one-way) connections. One field thread asks.
    private Dictionary<long, int>? islands;
    private int islandCount;

    public int Island(long polyRef) {
        Dictionary<long, int> labels = LazyInitializer.EnsureInitialized(ref islands);
        lock (labels) {
            if (labels.TryGetValue(polyRef, out int island)) {
                return island;
            }
            island = ++islandCount;
            foreach (long linked in AgentNavigation.LinkedPolys(navMesh, polyRef)) {
                labels[linked] = island;
            }
            return island;
        }
    }

    public void Dispose() {

    }
}
