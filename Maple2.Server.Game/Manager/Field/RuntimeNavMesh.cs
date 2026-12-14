using System.Numerics;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Recast;
using DotRecast.Recast.Geom;
using DotRecast.Recast.Toolset;
using DotRecast.Recast.Toolset.Builder;
using Maple2.Model.Game.Field;
using Maple2.Tools.DotRecast;

namespace Maple2.Server.Game.Manager.Field;

// A navmesh built while the server runs (our design, not retail): a design lab room's Start builds one from its map's
// collision with the room's cubes in it (FieldCollision.WithCells). It is tiled, with the ingest's build settings
// (DotRecastHelper.NavMeshBuildSettings) and the ingest's area flags, and gets the 1-block step links the ingested
// navmeshes get (NavMeshStepLinks). The geometry is the collision itself: one closed box per solid column span, per
// oriented box, and the mesh triangles as they are.
public static class RuntimeNavMesh {
    // A tile's edge in heightfield cells: 6.4 navmesh units, 640 map units (a little over 4 cubes).
    public const int TileCells = 128;
    // The tiles a build may have. A design lab room (25 x 25 cells of 150) takes 6 x 6 = 36.
    public const int MaxTiles = 1024;

    public enum Status { Built, Empty, TooLarge, OverBudget, Superseded }

    public readonly record struct Stats(int Triangles, int Tiles, int BuiltTiles, int Polys, int Links);

    // Builds the navmesh of the collision. clock (ms) and budgetMs bound the build: it stops between tiles once the
    // budget is spent (OverBudget, no mesh). The clock is the caller's, so tests run it fake. superseded, asked before
    // each tile, stops it as well (Superseded, no mesh): a newer build came or the field went.
    public static Status Build(FieldCollision collision, Func<long> clock, long budgetMs, out DtNavMesh? mesh, out Stats stats,
            Func<bool>? superseded = null) {
        mesh = null;
        long start = clock();
        (float[] verts, int[] faces) = Geometry(collision);
        int triangles = faces.Length / 3;
        stats = new Stats(triangles, 0, 0, 0, 0);
        if (triangles == 0) {
            return Status.Empty;
        }

        RcNavMeshBuildSettings settings = DotRecastHelper.NavMeshBuildSettings;
        var geom = new SimpleInputGeomProvider(verts, faces);
        RcVec3f bmin = geom.GetMeshBoundsMin();
        RcVec3f bmax = geom.GetMeshBoundsMax();
        RcConfig cfg = Config(settings);
        RcRecast.CalcGridSize(bmin, bmax, cfg.Cs, out int gridWidth, out int gridHeight);
        int tilesX = (gridWidth + TileCells - 1) / TileCells;
        int tilesZ = (gridHeight + TileCells - 1) / TileCells;
        stats = stats with { Tiles = tilesX * tilesZ };
        if (tilesX * tilesZ > MaxTiles) {
            return Status.TooLarge;
        }

        bool[] used = UsedTiles(verts, faces, bmin, tilesX, tilesZ, TileCells * cfg.Cs, cfg.BorderSize * cfg.Cs);
        var tiles = new List<DtMeshData>();
        int maxPolys = 0;
        var builder = new RcBuilder();
        for (int tz = 0; tz < tilesZ; tz++) {
            for (int tx = 0; tx < tilesX; tx++) {
                if (!used[tz * tilesX + tx]) {
                    continue;
                }
                if (superseded?.Invoke() == true) {
                    return Status.Superseded;
                }
                if (clock() - start > budgetMs) {
                    return Status.OverBudget;
                }
                var bcfg = new RcBuilderConfig(cfg, bmin, bmax, tx, tz);
                RcBuilderResult result = builder.Build(geom, bcfg, false);
                if (result.Mesh == null || result.Mesh.npolys == 0) {
                    continue;
                }
                DtMeshData? data = MeshData(cfg, result);
                if (data == null) {
                    continue;
                }
                tiles.Add(data);
                maxPolys = Math.Max(maxPolys, data.header.polyCount);
            }
        }
        if (tiles.Count == 0) {
            return Status.Empty;
        }

        var meshParams = new DtNavMeshParams {
            orig = bmin,
            tileWidth = TileCells * cfg.Cs,
            tileHeight = TileCells * cfg.Cs,
            maxTiles = tilesX * tilesZ,
            maxPolys = DtUtils.NextPow2(Math.Max(1, maxPolys)),
        };
        var raw = new DtNavMesh();
        if (raw.Init(meshParams, DotRecastHelper.VERTS_PER_POLY).Failed()) {
            return Status.TooLarge;
        }
        int polys = 0;
        foreach (DtMeshData data in tiles) {
            raw.AddTile(data, 0, 0, out _);
            polys += data.header.polyCount;
        }

        mesh = NavMeshStepLinks.BuildTiled(raw, collision, NpcGround.Lift(raw));
        stats = stats with { BuiltTiles = tiles.Count, Polys = polys, Links = OffMeshLinks(mesh) };
        return Status.Built;
    }

    // The ingest's settings (NavMeshMapper.CreateRcConfig) on tiles: the same cell size, agent and region sizes, filters
    // and walkable area.
    internal static RcConfig Config(RcNavMeshBuildSettings settings) {
        return new RcConfig(
            true, TileCells, TileCells, RcConfig.CalcBorder(settings.agentRadius, settings.cellSize),
            (RcPartition) settings.partitioning,
            settings.cellSize, settings.cellHeight,
            settings.agentMaxSlope, settings.agentHeight, settings.agentRadius, settings.agentMaxClimb,
            settings.minRegionSize * settings.minRegionSize * settings.cellSize * settings.cellSize,
            settings.mergedRegionSize * settings.mergedRegionSize * settings.cellSize * settings.cellSize,
            settings.edgeMaxLen, settings.edgeMaxError, settings.vertsPerPoly,
            settings.detailSampleDist, settings.detailSampleMaxError,
            settings.filterLowHangingObstacles, settings.filterLedgeSpans, settings.filterWalkableLowHeightSpans,
            SampleAreaModifications.SAMPLE_AREAMOD_WALKABLE, true);
    }

    // As the ingest makes a tile's data (NavMeshMapper.BuildMeshData): poly flags 1, then the area flags.
    private static DtMeshData? MeshData(RcConfig cfg, RcBuilderResult result) {
        RcPolyMesh pmesh = result.Mesh;
        RcPolyMeshDetail? dmesh = result.MeshDetail;
        for (int i = 0; i < pmesh.npolys; i++) {
            pmesh.flags[i] = 1;
        }
        var option = new DtNavMeshCreateParams {
            verts = pmesh.verts,
            vertCount = pmesh.nverts,
            polys = pmesh.polys,
            polyAreas = pmesh.areas,
            polyFlags = pmesh.flags,
            polyCount = pmesh.npolys,
            nvp = pmesh.nvp,
            walkableHeight = cfg.WalkableHeightWorld,
            walkableRadius = cfg.WalkableRadiusWorld,
            walkableClimb = cfg.WalkableClimbWorld,
            bmin = pmesh.bmin,
            bmax = pmesh.bmax,
            cs = cfg.Cs,
            ch = cfg.Ch,
            buildBvTree = true,
            offMeshConCount = 0,
            offMeshConVerts = [],
            offMeshConRad = [],
            offMeshConDir = [],
            offMeshConAreas = [],
            offMeshConFlags = [],
            offMeshConUserID = [],
            tileX = result.TileX,
            tileZ = result.TileZ,
        };
        if (dmesh != null) {
            option.detailMeshes = dmesh.meshes;
            option.detailVerts = dmesh.verts;
            option.detailVertsCount = dmesh.nverts;
            option.detailTris = dmesh.tris;
            option.detailTriCount = dmesh.ntris;
        }
        DtMeshData? data = DtNavMeshBuilder.CreateNavMeshData(option);
        return data == null ? null : DemoNavMeshBuilder.UpdateAreaAndFlags(data);
    }

    // The tiles whose area (with the border the tile's heightfield reads beyond it) some triangle reaches.
    private static bool[] UsedTiles(float[] verts, int[] faces, RcVec3f bmin, int tilesX, int tilesZ, float tileSize, float border) {
        var used = new bool[tilesX * tilesZ];
        for (int i = 0; i < faces.Length; i += 3) {
            float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
            for (int k = 0; k < 3; k++) {
                int v = faces[i + k] * 3;
                minX = Math.Min(minX, verts[v]);
                maxX = Math.Max(maxX, verts[v]);
                minZ = Math.Min(minZ, verts[v + 2]);
                maxZ = Math.Max(maxZ, verts[v + 2]);
            }
            int x0 = Math.Clamp((int) MathF.Floor((minX - border - bmin.X) / tileSize), 0, tilesX - 1);
            int x1 = Math.Clamp((int) MathF.Floor((maxX + border - bmin.X) / tileSize), 0, tilesX - 1);
            int z0 = Math.Clamp((int) MathF.Floor((minZ - border - bmin.Z) / tileSize), 0, tilesZ - 1);
            int z1 = Math.Clamp((int) MathF.Floor((maxZ + border - bmin.Z) / tileSize), 0, tilesZ - 1);
            for (int z = z0; z <= z1; z++) {
                for (int x = x0; x <= x1; x++) {
                    used[z * tilesX + x] = true;
                }
            }
        }
        return used;
    }

    private static int OffMeshLinks(DtNavMesh mesh) {
        int count = 0;
        for (int t = 0; t < mesh.GetMaxTiles(); t++) {
            count += mesh.GetTile(t)?.data?.header.offMeshConCount ?? 0;
        }
        return count;
    }

    // The collision as triangles in navmesh space, each with its front out of the solid (Recast takes a triangle whose
    // front faces up as a floor).
    internal static (float[] Verts, int[] Faces) Geometry(FieldCollision collision) {
        var verts = new List<float>();
        var faces = new List<int>();
        const float half = 0.5f * FieldCollision.Block;
        foreach ((int x, int y, int bottom, int top) in collision.Spans()) {
            var center = new Vector3(x * FieldCollision.Block, y * FieldCollision.Block, 0.5f * (bottom + top) * FieldCollision.Block);
            var size = new Vector3(half, half, 0.5f * (top - bottom) * FieldCollision.Block);
            AddBox(verts, faces, center, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, size);
        }
        foreach (FieldCollision.Box box in collision.SolidBoxes().Concat(collision.FloorOnlyBoxes())) {
            AddBox(verts, faces, box.Center, box.AxisX, box.AxisY, box.AxisZ, box.Half);
        }
        foreach (FieldCollision.Triangle triangle in collision.Triangles) {
            int first = verts.Count / 3;
            AddVertex(verts, triangle.A);
            AddVertex(verts, triangle.B);
            AddVertex(verts, triangle.C);
            faces.AddRange([first, first + 1, first + 2]);
        }
        return (verts.ToArray(), faces.ToArray());
    }

    // The six faces of a box, two triangles each, wound so each front faces out.
    private static void AddBox(List<float> verts, List<int> faces, Vector3 center, Vector3 axisX, Vector3 axisY, Vector3 axisZ, Vector3 half) {
        int first = verts.Count / 3;
        Vector3 ex = axisX * half.X, ey = axisY * half.Y, ez = axisZ * half.Z;
        for (int i = 0; i < 8; i++) {
            AddVertex(verts, center + ((i & 1) != 0 ? ex : -ex) + ((i & 2) != 0 ? ey : -ey) + ((i & 4) != 0 ? ez : -ez));
        }
        // Each face: its four corners (by the bits above, in order round the face) and its outward direction.
        ReadOnlySpan<int> quads = [
            0, 2, 6, 4, // -x
            1, 5, 7, 3, // +x
            0, 4, 5, 1, // -y
            2, 3, 7, 6, // +y
            0, 1, 3, 2, // -z
            4, 6, 7, 5, // +z
        ];
        Vector3[] outward = [-ex, ex, -ey, ey, -ez, ez];
        for (int f = 0; f < 6; f++) {
            int a = quads[4 * f], b = quads[4 * f + 1], c = quads[4 * f + 2], d = quads[4 * f + 3];
            Vector3 pa = Corner(center, ex, ey, ez, a), pb = Corner(center, ex, ey, ez, b), pc = Corner(center, ex, ey, ez, c);
            bool flip = Vector3.Dot(Vector3.Cross(pb - pa, pc - pa), outward[f]) < 0;
            if (flip) {
                faces.AddRange([first + a, first + c, first + b, first + a, first + d, first + c]);
            } else {
                faces.AddRange([first + a, first + b, first + c, first + a, first + c, first + d]);
            }
        }
    }

    private static Vector3 Corner(Vector3 center, Vector3 ex, Vector3 ey, Vector3 ez, int i) =>
        center + ((i & 1) != 0 ? ex : -ex) + ((i & 2) != 0 ? ey : -ey) + ((i & 4) != 0 ? ez : -ez);

    private static void AddVertex(List<float> verts, Vector3 world) {
        RcVec3f point = DotRecastHelper.ToNavMeshSpace(world);
        verts.Add(point.X);
        verts.Add(point.Y);
        verts.Add(point.Z);
    }
}
