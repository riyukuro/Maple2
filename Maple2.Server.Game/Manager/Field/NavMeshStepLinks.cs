using System.Numerics;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Recast.Toolset.Builder;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Tools.DotRecast;

namespace Maple2.Server.Game.Manager.Field;

/// <summary>
/// Builds bidirectional one-block step jump links (<see cref="DtDetour.DT_OFFMESH_CON_BIDIR"/>) between cardinally
/// adjacent walkable block tops that differ by one block height (150 map units). The navmeshes are built with
/// <c>agentMaxClimb = 0.7</c> (70 map units) and no off-mesh connections, so every 1-block step disconnects block tops
/// into separate islands. On the original servers, mobs cross 1-block steps up and down via relative <c>Jump_A</c>
/// sync blocks (on the original server, all 3,654 relative jump entries have |dz| = 147..153 and 0 two-block jumps).
/// Links carry <see cref="SampleAreaModifications.SAMPLE_POLYFLAGS_JUMP"/> so walk-only queries (friendly town npcs,
/// spawn spread, breakable drops, patrols, nearest-poly lookups) ignore them.
/// </summary>
public static class NavMeshStepLinks {
    public const float Block = Constant.BlockSize;
    public const float MinStepHeight = 120f;
    public const float MaxStepHeight = 165f;
    public const float JumpAreaCost = 4.0f;

    // Horizontal snap tolerance (navmesh units, 1 = 100 map units) when checking if a block center lies on a poly.
    private const float CenterSnapRadius = 0.25f;
    // Endpoint radius for generated off-mesh connections (navmesh units).
    private const float LinkRadius = 0.4f;
    // Vertical deduplication threshold for stacked floors in the same column (map units).
    private const float ColumnFloorMerge = 50f;
    // Headroom probes above the upper floor height over the lower block (map units).
    private const float HeadroomLow = 35f;
    private const float HeadroomHigh = 110f;
    // Vertical clearance over the upper floor when sweeping for a wall/railing across the step (map units).
    private const float LedgeWallStep = 10f;

    private readonly record struct FloorCell(long PolyRef, RcVec3f NavPos, Vector3 WorldPos, float GroundZ);

    public static DtNavMesh Build(DtNavMesh source, FieldCollision? collision, float lift) {
        if (source.GetMaxTiles() != 1) {
            return source;
        }
        DtMeshTile? tile = source.GetTile(0);
        DtMeshData? data = tile?.data;
        if (tile == null || data == null || data.header.polyCount == 0) {
            return source;
        }

        List<(RcVec3f Low, RcVec3f High)> links = FindLinks(source, tile, data, collision, lift);
        if (links.Count == 0) {
            return source;
        }

        DtMeshData augmentedData = AppendOffMeshConnections(data, links);
        DtNavMesh augmented = new();
        if (augmented.Init(augmentedData, DotRecastHelper.VERTS_PER_POLY, 0).Failed()) {
            return source;
        }
        return augmented;
    }

    // The links of a tiled navmesh (a runtime build, RuntimeNavMesh): found across every tile, each stored in the tile
    // of its low end (Detour starts a link in the tile that holds it) and landing in that tile or a neighbour.
    public static DtNavMesh BuildTiled(DtNavMesh source, FieldCollision? collision, float lift) {
        var tiles = new List<DtMeshTile>();
        for (int t = 0; t < source.GetMaxTiles(); t++) {
            DtMeshTile? tile = source.GetTile(t);
            if (tile?.data != null && tile.data.header.polyCount > 0) {
                tiles.Add(tile);
            }
        }
        var query = new DtNavMeshQuery(source);
        var columns = new Dictionary<(int X, int Y), List<FloorCell>>();
        foreach (DtMeshTile tile in tiles) {
            AddFloorCells(columns, query, source, tile, tile.data, collision, lift);
        }
        List<(FloorCell Low, FloorCell High)> links = LinksOf(columns, query, collision);
        if (links.Count == 0) {
            return source;
        }

        var byTile = new Dictionary<DtMeshTile, List<(RcVec3f Low, RcVec3f High)>>();
        foreach ((FloorCell low, FloorCell high) in links) {
            if (source.GetTileAndPolyByRef(low.PolyRef, out DtMeshTile tile, out _).Failed()) {
                continue;
            }
            if (!byTile.TryGetValue(tile, out List<(RcVec3f Low, RcVec3f High)>? list)) {
                byTile[tile] = list = [];
            }
            list.Add((low.NavPos, high.NavPos));
        }

        // Every tile is copied, linked or not: Detour writes a poly's links into it as the tile is added, so a poly of
        // the source must not go into a second mesh. The poly bound covers the tiles with their links (a poly ref's
        // bits come from it).
        var data = new List<DtMeshData>(tiles.Count);
        int maxPolys = 0;
        foreach (DtMeshTile tile in tiles) {
            DtMeshData copy = AppendOffMeshConnections(tile.data, byTile.GetValueOrDefault(tile) ?? [], tile.data.header.bmin, tile.data.header.bmax);
            data.Add(copy);
            maxPolys = Math.Max(maxPolys, copy.header.polyCount);
        }
        DtNavMeshParams sourceParams = source.GetParams();
        var meshParams = new DtNavMeshParams {
            orig = sourceParams.orig,
            tileWidth = sourceParams.tileWidth,
            tileHeight = sourceParams.tileHeight,
            maxTiles = sourceParams.maxTiles,
            maxPolys = DtUtils.NextPow2(Math.Max(sourceParams.maxPolys, maxPolys)),
        };
        var augmented = new DtNavMesh();
        if (augmented.Init(meshParams, DotRecastHelper.VERTS_PER_POLY).Failed()) {
            return source;
        }
        foreach (DtMeshData tileData in data) {
            if (augmented.AddTile(tileData, 0, 0, out _).Failed()) {
                return source;
            }
        }
        return augmented;
    }

    private static List<(RcVec3f Low, RcVec3f High)> FindLinks(DtNavMesh mesh, DtMeshTile tile, DtMeshData data, FieldCollision? collision, float lift) {
        var query = new DtNavMeshQuery(mesh);
        var columns = new Dictionary<(int X, int Y), List<FloorCell>>();
        AddFloorCells(columns, query, mesh, tile, data, collision, lift);
        return LinksOf(columns, query, collision).Select(link => (link.Low.NavPos, link.High.NavPos)).ToList();
    }

    private static void AddFloorCells(Dictionary<(int X, int Y), List<FloorCell>> columns, DtNavMeshQuery query, DtNavMesh mesh,
                                      DtMeshTile tile, DtMeshData data, FieldCollision? collision, float lift) {
        DtQueryDefaultFilter walkFilter = Navigation.WalkFilter();
        long baseRef = mesh.GetPolyRefBase(tile);

        for (int pi = 0; pi < data.header.polyCount; pi++) {
            DtPoly poly = data.polys[pi];
            long polyRef = baseRef | (uint) pi;
            if (poly.GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION || poly.vertCount < 3 || !walkFilter.PassFilter(polyRef, tile, poly)) {
                continue;
            }

            float minX = float.MaxValue, maxX = float.MinValue;
            float minY = float.MaxValue, maxY = float.MinValue;
            float minZ = float.MaxValue, maxZ = float.MinValue;
            for (int vi = 0; vi < poly.vertCount; vi++) {
                int o = poly.verts[vi] * 3;
                Vector3 w = DotRecastHelper.FromNavMeshSpace(new RcVec3f(data.verts[o], data.verts[o + 1], data.verts[o + 2]));
                if (w.X < minX) minX = w.X;
                if (w.X > maxX) maxX = w.X;
                if (w.Y < minY) minY = w.Y;
                if (w.Y > maxY) maxY = w.Y;
                if (w.Z < minZ) minZ = w.Z;
                if (w.Z > maxZ) maxZ = w.Z;
            }

            int cx0 = FieldCollision.CellOf(minX - 30f);
            int cx1 = FieldCollision.CellOf(maxX + 30f);
            int cy0 = FieldCollision.CellOf(minY - 30f);
            int cy1 = FieldCollision.CellOf(maxY + 30f);
            float midZ = 0.5f * (minZ + maxZ);

            for (int cx = cx0; cx <= cx1; cx++) {
                for (int cy = cy0; cy <= cy1; cy++) {
                    RcVec3f probe = DotRecastHelper.ToNavMeshSpace(new Vector3(cx * Block, cy * Block, midZ));
                    if (query.ClosestPointOnPoly(polyRef, probe, out RcVec3f closest, out bool posOverPoly).Failed()) {
                        continue;
                    }
                    float dx = closest.X - probe.X;
                    float dz = closest.Z - probe.Z;
                    if (!posOverPoly && dx * dx + dz * dz > CenterSnapRadius * CenterSnapRadius) {
                        continue;
                    }

                    Vector3 worldPos = DotRecastHelper.FromNavMeshSpace(closest);
                    float groundZ = collision?.GroundAt(worldPos.X, worldPos.Y, worldPos.Z, NpcGround.MeshReachUp, NpcGround.MeshReachDown)
                        ?? (NpcGround.Stand(worldPos.Z, lift) + NpcGround.Depth);

                    if (!columns.TryGetValue((cx, cy), out List<FloorCell>? list)) {
                        columns[(cx, cy)] = list = [];
                    }
                    bool duplicate = false;
                    foreach (FloorCell existing in list) {
                        if (MathF.Abs(existing.GroundZ - groundZ) < ColumnFloorMerge) {
                            duplicate = true;
                            break;
                        }
                    }
                    if (!duplicate) {
                        list.Add(new FloorCell(polyRef, closest, worldPos, groundZ));
                    }
                }
            }
        }
    }

    private static List<(FloorCell Low, FloorCell High)> LinksOf(Dictionary<(int X, int Y), List<FloorCell>> columns, DtNavMeshQuery query,
                                                               FieldCollision? collision) {
        DtQueryDefaultFilter walkFilter = Navigation.WalkFilter();
        var links = new List<(FloorCell Low, FloorCell High)>();
        var rayPath = new List<long>();
        (int Dx, int Dy)[] cardinal = [(1, 0), (0, 1)];

        foreach (((int cx, int cy), List<FloorCell> listA) in columns) {
            foreach ((int dx, int dy) in cardinal) {
                if (!columns.TryGetValue((cx + dx, cy + dy), out List<FloorCell>? listB)) {
                    continue;
                }
                foreach (FloorCell a in listA) {
                    foreach (FloorCell b in listB) {
                        if (a.PolyRef == b.PolyRef) {
                            continue;
                        }
                        float step = MathF.Abs(b.GroundZ - a.GroundZ);
                        if (step < MinStepHeight || step > MaxStepHeight) {
                            continue;
                        }

                        // Skip adjacent cells that are already directly walkable in a straight line (ramps/stairs).
                        rayPath.Clear();
                        if (query.Raycast(a.PolyRef, a.NavPos, b.NavPos, walkFilter, out float t, out _, ref rayPath).Succeeded() && t >= 1f) {
                            continue;
                        }

                        FloorCell low = a.GroundZ < b.GroundZ ? a : b;
                        FloorCell high = a.GroundZ < b.GroundZ ? b : a;
                        if (!CanJumpAcross(collision, low, high)) {
                            continue;
                        }

                        links.Add((low, high));
                    }
                }
            }
        }

        return links;
    }

    private static bool CanJumpAcross(FieldCollision? collision, FloorCell low, FloorCell high) {
        if (collision == null || collision.IsEmpty) {
            return true;
        }

        // Neither endpoint's body may sit inside a solid.
        if (collision.Inside(new Vector3(low.WorldPos.X, low.WorldPos.Y, low.GroundZ + 0.5f * AgentNavigation.WALL_STEP))
            || collision.Inside(new Vector3(high.WorldPos.X, high.WorldPos.Y, high.GroundZ + 0.5f * AgentNavigation.WALL_STEP))) {
            return false;
        }

        // Headroom above the lower block up to the upper standing space (blocks jumps under overhangs/ceilings).
        if (collision.Inside(new Vector3(low.WorldPos.X, low.WorldPos.Y, high.GroundZ + HeadroomLow))
            || collision.Inside(new Vector3(low.WorldPos.X, low.WorldPos.Y, high.GroundZ + HeadroomHigh))) {
            return false;
        }

        // Any solid slab, overhang, bridge, or horizontal mesh ceiling directly over the lower cell
        // between low.GroundZ + 50 and high.GroundZ + WALL_BODY blocks jumping up from beneath it.
        float ceilMin = low.GroundZ + 50f;
        float ceilMax = high.GroundZ + AgentNavigation.WALL_BODY;
        if (collision.GroundAt(low.WorldPos.X, low.WorldPos.Y, ceilMax, 0f, ceilMax - ceilMin) is not null) {
            return false;
        }

        // No wall, fence, or railing across the step at the upper floor's height (tested both ways for one-sided meshes).
        var fromAtHigh = new Vector3(low.WorldPos.X, low.WorldPos.Y, high.GroundZ);
        var toAtHigh = new Vector3(high.WorldPos.X, high.WorldPos.Y, high.GroundZ);
        if (collision.Blocked(fromAtHigh, toAtHigh, AgentNavigation.WALL_RADIUS, AgentNavigation.WALL_BODY, LedgeWallStep, out _)
            || collision.Blocked(toAtHigh, fromAtHigh, AgentNavigation.WALL_RADIUS, AgentNavigation.WALL_BODY, LedgeWallStep, out _)) {
            return false;
        }

        return true;
    }

    // tileMin/tileMax (a tiled mesh's tile bounds) give each link the side its high end lands on; without them the link
    // stays in its own tile (0xff).
    private static DtMeshData AppendOffMeshConnections(DtMeshData data, List<(RcVec3f Low, RcVec3f High)> links,
                                                       RcVec3f? tileMin = null, RcVec3f? tileMax = null) {
        int added = links.Count;
        int oldVerts = data.header.vertCount;
        int oldPolys = data.header.polyCount;
        int oldOffMesh = data.header.offMeshConCount;

        var newVerts = new float[(oldVerts + 2 * added) * 3];
        Array.Copy(data.verts, newVerts, oldVerts * 3);

        var newPolys = new DtPoly[oldPolys + added];
        for (int i = 0; i < oldPolys; i++) {
            DtPoly src = data.polys[i];
            var copy = new DtPoly(src.index, src.verts.Length) {
                flags = src.flags,
                vertCount = src.vertCount,
                areaAndtype = src.areaAndtype,
                firstLink = DtDetour.DT_NULL_LINK,
            };
            Array.Copy(src.verts, copy.verts, src.verts.Length);
            Array.Copy(src.neis, copy.neis, src.neis.Length);
            newPolys[i] = copy;
        }

        var newOffMesh = new DtOffMeshConnection[oldOffMesh + added];
        if (oldOffMesh > 0 && data.offMeshCons != null) {
            Array.Copy(data.offMeshCons, newOffMesh, oldOffMesh);
        }

        for (int i = 0; i < added; i++) {
            int v0 = oldVerts + 2 * i;
            int v1 = v0 + 1;
            (RcVec3f low, RcVec3f high) = links[i];
            newVerts[v0 * 3] = low.X;
            newVerts[v0 * 3 + 1] = low.Y;
            newVerts[v0 * 3 + 2] = low.Z;
            newVerts[v1 * 3] = high.X;
            newVerts[v1 * 3 + 1] = high.Y;
            newVerts[v1 * 3 + 2] = high.Z;

            int pi = oldPolys + i;
            var poly = new DtPoly(pi, DotRecastHelper.VERTS_PER_POLY);
            poly.verts[0] = v0;
            poly.verts[1] = v1;
            poly.vertCount = 2;
            poly.SetArea(SampleAreaModifications.SAMPLE_POLYAREA_TYPE_JUMP);
            poly.SetPolyType(DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION);
            poly.flags = SampleAreaModifications.SAMPLE_POLYFLAGS_JUMP;
            newPolys[pi] = poly;

            newOffMesh[oldOffMesh + i] = new DtOffMeshConnection {
                pos = [low, high],
                rad = LinkRadius,
                poly = pi,
                flags = DtDetour.DT_OFFMESH_CON_BIDIR,
                side = tileMin is { } min && tileMax is { } max ? Side(high, min, max) : 0xff,
                userId = 0,
            };
        }

        var header = new DtMeshHeader {
            magic = data.header.magic,
            version = data.header.version,
            x = data.header.x,
            y = data.header.y,
            layer = data.header.layer,
            userId = data.header.userId,
            polyCount = oldPolys + added,
            vertCount = oldVerts + 2 * added,
            maxLinkCount = data.header.maxLinkCount + added * 6,
            detailMeshCount = data.header.detailMeshCount,
            detailVertCount = data.header.detailVertCount,
            detailTriCount = data.header.detailTriCount,
            bvNodeCount = data.header.bvNodeCount,
            offMeshConCount = oldOffMesh + added,
            offMeshBase = oldOffMesh == 0 ? oldPolys : data.header.offMeshBase,
            walkableHeight = data.header.walkableHeight,
            walkableRadius = data.header.walkableRadius,
            walkableClimb = data.header.walkableClimb,
            bmin = data.header.bmin,
            bmax = data.header.bmax,
            bvQuantFactor = data.header.bvQuantFactor,
        };

        return new DtMeshData {
            header = header,
            verts = newVerts,
            polys = newPolys,
            detailMeshes = data.detailMeshes,
            detailVerts = data.detailVerts,
            detailTris = data.detailTris,
            bvTree = data.bvTree,
            offMeshCons = newOffMesh,
        };
    }

    // Detour's side of a point against a tile (dtClassifyOffMeshPoint): 0..7 round the tile from +x, 0xff inside it.
    internal static int Side(RcVec3f point, RcVec3f min, RcVec3f max) {
        const int xp = 1, zp = 2, xm = 4, zm = 8;
        int code = (point.X >= max.X ? xp : 0) | (point.Z >= max.Z ? zp : 0) | (point.X < min.X ? xm : 0) | (point.Z < min.Z ? zm : 0);
        return code switch {
            xp => 0,
            xp | zp => 1,
            zp => 2,
            xm | zp => 3,
            xm => 4,
            xm | zm => 5,
            zm => 6,
            xp | zm => 7,
            _ => 0xff,
        };
    }
}
