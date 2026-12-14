using DotRecast.Detour;
using DotRecast.Detour.Crowd;
using Maple2.Model.Game;
using Maple2.Model.Game.Field;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Game.Manager.Field;

// A design lab room's navmesh from its cubes (our design, not retail): a Start (DesignLabRoom.Play) builds it from the
// map's collision with the cubes in it (RuntimeNavMesh) beside the field thread, and the field thread swaps it in
// (UseNavMesh). Placing a cube changes nothing until the next Start.
public partial class FieldManager {
    // Builds at once across the server: the rest wait their turn (a channel's 50 rooms starting together queue here,
    // their fields running meanwhile).
    public static readonly int NavmeshBuildSlots = Math.Max(1, Environment.ProcessorCount / 4);
    private static readonly SemaphoreSlim NavmeshSlots = new(NavmeshBuildSlots);
    // One build's time once it has its slot (RuntimeNavMesh.Build stops past it, keeping the mesh the room has). A floor
    // over the whole room takes 36 tiles, measured at 0.3-0.7 s in all on a loaded machine: the budget leaves
    // room over that.
    public const long NavmeshBudgetMs = 15000;

    // The build asked for last: one that is not, when its slot comes or its mesh is ready, does nothing (a newer Start
    // supersedes it).
    private int navmeshGeneration;

    // A build that no longer counts: a newer Start came, or the field is going (Dispose marks itself as it begins,
    // before the thread ends and the navigation goes).
    private bool NavmeshObsolete(int generation) =>
        Disposed || Volatile.Read(ref disposing) != 0 || generation != Volatile.Read(ref navmeshGeneration);

    // The room's navmesh again from the map and its cubes now. The task ends with the build's status (Superseded when a
    // newer one came first); a Built mesh is swapped in on the field thread at its next update.
    public Task<RuntimeNavMesh.Status> RebuildNavigation() {
        List<(int X, int Y, int Z)> cells = DesignLabCubes?.Snapshot().Select(cube => ((int) cube.Position.X, (int) cube.Position.Y, (int) cube.Position.Z)).ToList() ?? [];
        return RebuildNavigation(cells);
    }

    // The cells are copied at the call: a caller's list changed later does not reach the build.
    public Task<RuntimeNavMesh.Status> RebuildNavigation(IReadOnlyCollection<(int X, int Y, int Z)> cells) {
        (int X, int Y, int Z)[] snapshot = cells.ToArray();
        FieldCollision map = AccelerationStructure?.Collision ?? new FieldCollision();
        int generation = Interlocked.Increment(ref navmeshGeneration);
        return Task.Run(async () => {
            await NavmeshSlots.WaitAsync().ConfigureAwait(false);
            try {
                if (NavmeshObsolete(generation)) {
                    return RuntimeNavMesh.Status.Superseded;
                }
                long start = Environment.TickCount64;
                FieldCollision merged = map.WithCells(snapshot);
                // Superseded between tiles too: an obsolete build gives its slot up at once.
                RuntimeNavMesh.Status status = RuntimeNavMesh.Build(merged, () => Environment.TickCount64, NavmeshBudgetMs,
                    out DtNavMesh? mesh, out RuntimeNavMesh.Stats stats, () => NavmeshObsolete(generation));
                logger.Debug("[Navmesh] map {MapId} {Cubes} cubes: {Status} in {Ms} ms, {Tiles} tiles, {Polys} polys, {Links} step links",
                    MapId, snapshot.Length, status, Environment.TickCount64 - start, stats.BuiltTiles, stats.Polys, stats.Links);
                if (status == RuntimeNavMesh.Status.Built && mesh != null && !NavmeshObsolete(generation)) {
                    RunOnField(() => {
                        if (!NavmeshObsolete(generation)) {
                            UseNavMesh(mesh, merged);
                        }
                    });
                }
                return status;
            } catch (Exception ex) {
                logger.Error(ex, "[Navmesh] map {MapId} build failed", MapId);
                throw;
            } finally {
                NavmeshSlots.Release();
            }
        });
    }

    // On the field thread: the field walks the new navmesh. Every npc and pet that had an agent gets one on the new
    // crowd where it stands and plans its path again; one made without (no navigation) stays without. A walk drops the
    // step it was on and the target it missed (both of the old mesh), and a pet forgets the islands it kept.
    internal void UseNavMesh(DtNavMesh mesh, FieldCollision collision) {
        Navigation.Use(mesh, collision);
        foreach (FieldNpc npc in Npcs.Values.Concat(Mobs.Values).Concat(Pets.Values)) {
            (npc as FieldPet)?.ClearFloorCache();
            if (npc.Navigation == null) {
                continue;
            }
            DtCrowdAgent agent = Navigation.AddAgent(npc.Value.Metadata, npc.Position);
            npc.Navigation.Rebind(agent, Navigation.Crowd);
            npc.MovementState.NavMeshChanged();
        }
    }
}
