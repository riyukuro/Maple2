using System.Numerics;
using Maple2.Model.Error;
using Maple2.Model.Metadata;

namespace Maple2.Model.Validators;

// Walkable bounds and grid path planning for placed maids on a home plot.
//
// The indoor home map's static navmesh spans the full 25x25 floor regardless of the owner's current
// plot area (4..25) and knows nothing about placed furnishing cubes or raised floors. On the
// original server, active home maids wander across open floor cells within their current home plot
// and avoid cells occupied by other cubes, staying at z = floorTop - 1; expired maids stay idle on
// their cube.
public static class HomePlotWalkRules {
    public readonly record struct CubeEntry(long CubeId, bool IsSolid);

    // Inset from the plot's outer cliff edge and from adjacent occupied cubes (matches the navmesh
    // agent radius of 30 map units so the maid's body stays on the floor tile and clear of furniture).
    public const float EdgeMargin = 30f;

    // Standing offset below a block top (matches NpcGround.Depth).
    private const float StandDepth = 1f;

    private static readonly (int Dx, int Dy)[] CardinalSteps = [(1, 0), (-1, 0), (0, 1), (0, -1)];

    // World XY bounds of a home plot of the given area, inset by margin from the outer tile edges.
    // Plot cells span x, y in [-(area - 1), 0] (CubeEditRules.HomeBounds), each 150 units wide
    // centered at cell * 150.
    public static float MinXY(int area, float margin = EdgeMargin) {
        int clampedArea = Math.Max(1, area);
        return -(clampedArea - 1) * Constant.BlockSize - Constant.BlockSize / 2f + margin;
    }

    public static float MaxXY(int area, float margin = EdgeMargin) => Constant.BlockSize / 2f - margin;

    public static bool InPlot(Vector3 position, int area, float margin = EdgeMargin) {
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y)) {
            return false;
        }
        float min = MinXY(area, margin);
        float max = MaxXY(area, margin);
        return position.X >= min && position.X <= max && position.Y >= min && position.Y <= max;
    }

    public static Vector3 ClampToPlot(Vector3 position, int area, float margin = EdgeMargin) {
        float min = MinXY(area, margin);
        float max = MaxXY(area, margin);
        float x = float.IsFinite(position.X) ? Math.Clamp(position.X, min, max) : (min + max) * 0.5f;
        float y = float.IsFinite(position.Y) ? Math.Clamp(position.Y, min, max) : (min + max) * 0.5f;
        return new Vector3(x, y, position.Z);
    }

    public static (int X, int Y, int Z) CellOf(Vector3 position) {
        int x = (int) MathF.Round(position.X / Constant.BlockSize);
        int y = (int) MathF.Round(position.Y / Constant.BlockSize);
        int z = (int) MathF.Round((position.Z + StandDepth) / Constant.BlockSize);
        return (x, y, z);
    }

    // Whether cell (x, y, z) is a walkable floor cell inside a home of the given area and height.
    // Any cube at (x, y, z) other than the maid's own cube (ignoreCubeUid) blocks the cell. Floor
    // level z == 1 rests on the home's built-in base floor; higher floors require a solid supporting
    // cube (IsSolidCube) at (x, y, z - 1).
    public static bool IsWalkableCell(int x, int y, int z, int area, int height,
                                      IReadOnlyDictionary<(int X, int Y, int Z), CubeEntry> cubes, long ignoreCubeUid) {
        if (CubeEditRules.HomeBounds(x, y, z, area, height) != UgcMapError.s_ugcmap_ok) {
            return false;
        }
        if (cubes.TryGetValue((x, y, z), out CubeEntry atCell) && atCell.CubeId != ignoreCubeUid) {
            return false;
        }
        return z == 1 || (z > 1 && cubes.TryGetValue((x, y, z - 1), out CubeEntry below) && below.IsSolid);
    }

    // Whether a world position is inside the plot's safe bounds and sits on a walkable floor cell.
    public static bool IsWalkablePosition(Vector3 position, int area, int height,
                                          IReadOnlyDictionary<(int X, int Y, int Z), CubeEntry> cubes, long ignoreCubeUid) {
        if (!InPlot(position, area)) {
            return false;
        }
        (int cx, int cy, int cz) = CellOf(position);
        return IsWalkableCell(cx, cy, cz, area, height, cubes, ignoreCubeUid);
    }

    // Finds a safe walkable position on origin's floor level when the maid's current cell becomes
    // unwalkable (e.g. a cube was placed on her, her floor was removed, or the home shrank under her).
    // Prefers origin when walkable, otherwise the nearest walkable cell in the plot, falling back to
    // ClampToPlot only when no walkable cell exists on that floor.
    public static Vector3 FindNearestWalkablePosition(Vector3 position, Vector3 origin, int area, int height,
                                                      IReadOnlyDictionary<(int X, int Y, int Z), CubeEntry> cubes, long ignoreCubeUid) {
        float z = origin.Z;
        (int ox, int oy, int floorZ) = CellOf(origin);
        if (IsWalkableCell(ox, oy, floorZ, area, height, cubes, ignoreCubeUid)) {
            Vector3 home = ClampToPlot(origin, area) with { Z = z };
            if (IsWalkablePosition(home, area, height, cubes, ignoreCubeUid)) {
                return home;
            }
            return new Vector3(ox * Constant.BlockSize, oy * Constant.BlockSize, z);
        }

        int minCell = -(Math.Max(1, area) - 1);
        float bestDistSq = float.PositiveInfinity;
        (int X, int Y)? bestCell = null;
        for (int cx = minCell; cx <= 0; cx++) {
            for (int cy = minCell; cy <= 0; cy++) {
                if (!IsWalkableCell(cx, cy, floorZ, area, height, cubes, ignoreCubeUid)) {
                    continue;
                }
                float dx = cx * Constant.BlockSize - position.X;
                float dy = cy * Constant.BlockSize - position.Y;
                float distSq = dx * dx + dy * dy;
                if (distSq < bestDistSq) {
                    bestDistSq = distSq;
                    bestCell = (cx, cy);
                }
            }
        }

        if (bestCell is { } found) {
            return new Vector3(found.X * Constant.BlockSize, found.Y * Constant.BlockSize, z);
        }
        return ClampToPlot(position, area) with { Z = z };
    }

    // Plans one bounded walk for a home maid from current within moveArea of origin, staying inside
    // walkable cells of the current plot and clear of occupied cubes. Returns null when the maid
    // should stand in place or when current is not walkable (callers relocate instead of walking
    // through obstacles).
    public static List<Vector3>? PlanWalk(Vector3 current, Vector3 origin, float moveArea, int area, int height,
                                          IReadOnlyDictionary<(int X, int Y, int Z), CubeEntry> cubes, long ignoreCubeUid, Random random) {
        if (!float.IsFinite(moveArea) || moveArea <= 0 || area < 1 || height < 1) {
            return null;
        }

        float z = origin.Z;
        (int _, int _, int floorZ) = CellOf(origin);
        (int sx, int sy, _) = CellOf(current);

        if (!IsWalkableCell(sx, sy, floorZ, area, height, cubes, ignoreCubeUid)) {
            return null;
        }

        float maxDistSq = moveArea * moveArea;
        var start = (sx, sy);
        var parent = new Dictionary<(int X, int Y), (int X, int Y)?> { [start] = null };
        var reachable = new List<(int X, int Y)> { start };
        var queue = new Queue<(int X, int Y)>();
        queue.Enqueue(start);

        while (queue.Count > 0) {
            (int cx, int cy) = queue.Dequeue();
            foreach ((int dx, int dy) in CardinalSteps) {
                int nx = cx + dx;
                int ny = cy + dy;
                var next = (nx, ny);
                if (parent.ContainsKey(next)) {
                    continue;
                }
                if (!IsWalkableCell(nx, ny, floorZ, area, height, cubes, ignoreCubeUid)) {
                    continue;
                }
                float wx = nx * Constant.BlockSize - origin.X;
                float wy = ny * Constant.BlockSize - origin.Y;
                if (wx * wx + wy * wy > maxDistSq) {
                    continue;
                }
                parent[next] = (cx, cy);
                reachable.Add(next);
                queue.Enqueue(next);
            }
        }

        (int tx, int ty) = reachable[random.Next(reachable.Count)];
        float half = Constant.BlockSize / 2f;
        float plotMin = MinXY(area);
        float plotMax = MaxXY(area);

        float xMin = Math.Max(plotMin, tx * Constant.BlockSize - half + (IsWalkableCell(tx - 1, ty, floorZ, area, height, cubes, ignoreCubeUid) ? 0f : EdgeMargin));
        float xMax = Math.Min(plotMax, tx * Constant.BlockSize + half - (IsWalkableCell(tx + 1, ty, floorZ, area, height, cubes, ignoreCubeUid) ? 0f : EdgeMargin));
        float yMin = Math.Max(plotMin, ty * Constant.BlockSize - half + (IsWalkableCell(tx, ty - 1, floorZ, area, height, cubes, ignoreCubeUid) ? 0f : EdgeMargin));
        float yMax = Math.Min(plotMax, ty * Constant.BlockSize + half - (IsWalkableCell(tx, ty + 1, floorZ, area, height, cubes, ignoreCubeUid) ? 0f : EdgeMargin));

        float targetX = xMax > xMin ? xMin + (float) random.NextDouble() * (xMax - xMin) : (xMin + xMax) * 0.5f;
        float targetY = yMax > yMin ? yMin + (float) random.NextDouble() * (yMax - yMin) : (yMin + yMax) * 0.5f;

        var cellChain = new List<(int X, int Y)>();
        for ((int X, int Y)? cur = (tx, ty); cur is { } c; cur = parent[c]) {
            cellChain.Add(c);
        }
        cellChain.Reverse();

        var waypoints = new List<Vector3>(cellChain.Count + 2);
        Vector3 startPoint = ClampToPlot(current, area) with { Z = z };
        waypoints.Add(startPoint);

        // Step through each cell center along the 4-connected chain (starting with startCell's own
        // center when leaving it) so every segment stays strictly inside walkable cells and never
        // clips across corners of occupied cubes or the plot edge.
        if (cellChain.Count > 1) {
            for (int i = 0; i < cellChain.Count; i++) {
                (int cx, int cy) = cellChain[i];
                AppendIfDistinct(waypoints, new Vector3(cx * Constant.BlockSize, cy * Constant.BlockSize, z));
            }
        }

        AppendIfDistinct(waypoints, new Vector3(targetX, targetY, z));
        return waypoints.Count >= 2 ? waypoints : null;
    }

    private static void AppendIfDistinct(List<Vector3> points, Vector3 next) {
        Vector3 prev = points[^1];
        if ((next - prev).LengthSquared() > 1f) {
            points.Add(next);
        }
    }
}
