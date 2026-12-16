using DotRecast.Detour;
using Maple2.Model.Metadata;
using Maple2.Tools.DotRecast;

namespace Maple2.Server.Game.Manager.Field;

// The height an npc stands at on the navmesh, in map units.
//
// Retail puts an npc on the floor one unit under the block top: retail npc z (NpcControl) sits at 149 mod 150 in about
// 91 % of blocks, KMS2 and GMS2 alike (148 in 4 %, a top itself in 2 %). The client draws the npc at that z plus 4 and
// does not drop it onto the ground itself.
//
// The navmesh lies above the block tops it was built from: Recast rounds a top up to its height grid (CELL_SIZE, 5 map
// units), so a top lands from 0 to 5 units up, by the map's grid offset and float error. Over the 1,197 navmeshes the
// commonest vertex height is 5 above a block top on 1,003 maps, the top itself on 124 and 1 to 4 on 45; a map can hold
// both 0 and 5 (52010069_qd: 267 and 257 vertices). An npc that took the navmesh height stood 0 to 5 units above the
// top, and 1 to 6 above retail.
public static class NpcGround {
    // How far under the block top an npc stands.
    public const float Depth = 1;

    // The navmesh's height grid in map units: a block top lies at most this far under the navmesh over it.
    public const float Cell = DotRecastHelper.CELL_SIZE * 100;

    // Float error allowed when a height is matched to a block top.
    private const float Slack = 0.5f;

    // The window over and under a navmesh height in which the map's collision floor under it is looked for. The
    // navmesh lies 0 to 13 over the floor (a poly spanning a step reads its height across the step), and up to a climb
    // (agentMaxClimb 70) under the top of a step the npc has just stepped onto; a floor more than half a block above
    // a navmesh point would leave no room for the agent there.
    public const float MeshReachUp = 75;
    public const float MeshReachDown = 90;

    // How far over and under a spawn, teleport or landing point its floor is looked for: half a cube up, as the
    // ingest places spawn points (SpawnGround), and down to the same depth.
    public const float SpawnReachUp = 75;
    public const float SpawnReachDown = 1500;

    // How far below an AI teleport or off-mesh jump landing its floor is looked for: one block (150), covering every
    // authored above-floor point (1 to 150: Erda TypeB at +150, Kandura at +130, Devorak at +100) without pulling
    // stacked-stage teleports or skyward escape jumps down to lower floors.
    public const float FloorReachDown = Constant.BlockSize;

    // The height an npc placed at z stands at over the collision floor under it: one under the floor, lifting a point
    // that is inside the solid under that floor; a point more than one grid step over it (a flier) keeps its height.
    public static float FloorStand(float z, float floor) {
        float stand = floor - Depth;
        return z - stand > Cell ? z : stand;
    }

    // The height an npc stands at over a navmesh height: a height at most one grid step above a block top is that top
    // (the floors); any other height (slopes, props, tops off the block grid) drops by the map's lift.
    public static float Stand(float meshZ, float lift) {
        float above = AboveTop(meshZ);
        float floor = above >= -Slack && above <= Cell + Slack ? meshZ - above : meshZ - lift;
        return floor - Depth;
    }

    // The height an npc spawned at spawnZ stands at, over the standing height of the navmesh under it (Stand). A point
    // on a block top whose navmesh floor reads at it or up to a block higher stands one under the top: the navmesh over
    // a top can read well over a grid step higher where its poly spans a step (7 over the top 1800 at 2550, -2550 on
    // 02000086, up to 13 for walkers there). Any other point more than one grid step off the navmesh floor (a flier's,
    // or one under another floor) keeps its height; the rest take the navmesh's standing height.
    public static float SpawnStand(float spawnZ, float navStand) {
        float rise = navStand + Depth - spawnZ;
        float above = AboveTop(spawnZ);
        if (MathF.Abs(above) <= Slack && rise >= -Slack && rise < Constant.BlockSize) {
            return spawnZ - above - Depth;
        }
        return MathF.Abs(rise) > Cell ? spawnZ : navStand;
    }

    // The navmesh height under a standing height, for a query point (the query takes the nearest poly).
    public static float MeshHeight(float standZ, float lift) {
        return standZ + Depth + lift;
    }

    // The map's lift: the commonest height of the navmesh vertices within one grid step above a block top (0 when the
    // navmesh has none).
    public static float Lift(DtNavMesh navMesh) {
        Span<int> counts = stackalloc int[(int) Cell + 1];
        for (int t = 0; t < navMesh.GetMaxTiles(); t++) {
            DtMeshData? data = navMesh.GetTile(t)?.data;
            if (data == null) {
                continue;
            }
            for (int i = 0; i < data.header.vertCount; i++) {
                int above = (int) MathF.Round(AboveTop(data.verts[i * 3 + 1] * 100));
                if (above >= 0 && above <= (int) Cell) {
                    counts[above]++;
                }
            }
        }

        int lift = 0;
        for (int i = 1; i < counts.Length; i++) {
            if (counts[i] > counts[lift]) {
                lift = i;
            }
        }
        return lift;
    }

    // The height over the nearest block top, -75 to 75.
    private static float AboveTop(float z) {
        return z - MathF.Round(z / Constant.BlockSize) * Constant.BlockSize;
    }
}
