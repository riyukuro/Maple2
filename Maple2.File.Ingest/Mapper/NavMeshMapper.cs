using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Extras.Jumplink;
using DotRecast.Detour.Io;
using DotRecast.Recast;
using DotRecast.Recast.Geom;
using DotRecast.Recast.Toolset;
using DotRecast.Recast.Toolset.Builder;
using DotRecast.Recast.Toolset.Tools;
using Maple2.Database.Context;
using Maple2.File.Flat;
using Maple2.File.Flat.maplestory2library;
using Maple2.File.Flat.physxmodellibrary;
using Maple2.File.Flat.standardmodellibrary;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.IO.Nif;
using Maple2.File.Parser.MapXBlock;
using Maple2.Tools;
using Maple2.Tools.DotRecast;
using Maple2.Tools.VectorMath;

namespace Maple2.File.Ingest.Mapper;

public class NavMeshMapper {
    private readonly HashSet<string> xBlocks;
    private readonly NavmeshInput input;
    private bool built; // GenerateNavMesh wrote a navmesh for the map being parsed
    private readonly bool inMemory; // Bake: the navmesh is kept in baked, no navmesh, hash or input file is read or written
    private DtNavMesh? baked;
    private readonly HashSet<int> upsidedownFaces = []; // make top faces of block that have another block on top of them non-walkable

    private const long BigMapCells = 20_000_000; // cells of the heightfield from which the build collects the solid heightfield at once
    private static readonly SemaphoreSlim BigMapTurn = new(1);
    // Debug .obj dump (CreateObjFile). The strings cost about a gigabyte on the largest maps, so they are only collected on request.
    private static readonly bool DumpObj = false;
    private readonly List<string> fileLines = []; // used for debugging
    private readonly HashSet<uint> mapLlids = []; // the nifs the current map's build looked up (NavmeshInput)

    private readonly List<Vector3> vertexBuffer = [
        new Vector3(-0.75f, 0.75f, 0.0f),
        new Vector3(-0.75f, -0.75f, 0.0f),
        new Vector3(-0.75f, -0.75f, 1.5f),
        new Vector3(-0.75f, 0.75f, 1.5f),
        new Vector3(0.75f, -0.75f, 0.0f),
        new Vector3(0.75f, -0.75f, 1.5f),
        new Vector3(0.75f, 0.75f, 0.0f),
        new Vector3(0.75f, 0.75f, 1.5f),
        // bottom face
        new Vector3(-0.75f, 0.75f, 0.75f),
        new Vector3(-0.75f, -0.75f, 0.75f),
        new Vector3(0.75f, -0.75f, 0.75f),
        new Vector3(0.75f, 0.75f, 0.75f),

    ];

    private readonly List<int> indexBuffer = [
        1,
        4,
        5,
        4,
        6,
        7,
        7,
        5,
        4,
        2,
        5,
        7,
        6,
        4,
        1,
        3,
        7,
        6,
        5,
        2,
        1,
        7,
        3,
        2,
        2,
        3,
        0,
        1,
        0,
        6,
        6,
        0,
        3,
        0,
        1,
        2,
        // bottom face
        11,
        10,
        9,
        9,
        8,
        11,
    ];

    // xBlockParser: the parser the ingest's map passes already use (building another type index took 10-30 s).
    // missingOnly: build only the maps that have no navmesh file at all; the others stay as they are, whatever they were
    // built from. The navmeshes of the submodule have no stored input, so without it the first run builds each of them again.
    public NavMeshMapper(MetadataContext db, M2dReader exportedReader, XBlockParser xBlockParser, bool missingOnly = false)
        : this(db.MapMetadata.Select(metadata => metadata.XBlock).ToHashSet(), exportedReader, xBlockParser, missingOnly) { }

    // xBlocks: the maps to build (the ones with a MapMetadata row).
    internal NavMeshMapper(HashSet<string> xBlocks, M2dReader exportedReader, XBlockParser xBlockParser, bool missingOnly = false) {
        this.xBlocks = xBlocks;

        Directory.CreateDirectory(Paths.NAVMESH_DIR);
        Directory.CreateDirectory(Paths.NAVMESH_HASH_DIR);

        input = new NavmeshInput(exportedReader);
        Map(exportedReader, xBlockParser, missingOnly);
    }

    // One map's build: everything it collects is its own, so several run at a time.
    private NavMeshMapper(NavmeshInput input) {
        xBlocks = [];
        this.input = input;
    }

    private NavMeshMapper(M2dReader exportedReader) {
        xBlocks = [];
        input = new NavmeshInput(exportedReader);
        inMemory = true;
    }

    // Builds one map's navmesh in memory and returns it (null when the build fails), without reading or writing the
    // navmesh, hash and input files: the tests bake maps with it and leave the stored navmeshes alone.
    internal static DtNavMesh? Bake(string xblock, M2dReader exportedReader, XBlockParser xBlockParser) {
        var mapper = new NavMeshMapper(exportedReader);
        xBlockParser.ParseMap(xblock, entities => mapper.GenerateNavMesh(xblock, entities));
        return mapper.baked;
    }

    private void Map(M2dReader exportedReader, XBlockParser xBlockParser, bool missingOnly) {
        // Check the stored navmeshes before parsing: on a repeat ingest nearly every map already has its
        // navmesh, and parsing every xblock only to skip them took ~25-50 s. A navmesh is kept when its file
        // matches its hash and it was built from the map's current input (NavmeshInput); the checks run in
        // parallel, the messages stay in map order. Only the other maps are parsed.
        List<string> pending = [];
        IEnumerable<string> wanted = XBlockNames(exportedReader).Where(xBlocks.Contains);
        if (missingOnly) {
            pending = Missing(wanted, Paths.NAVMESH_DIR);
        } else {
            foreach ((string xblock, bool current) in wanted
                         .AsParallel().AsOrdered()
                         .Select(xblock => (xblock, NavmeshHash.HasValidHash(xblock) && input.IsCurrent(xblock)))) {
                if (current) {
                    Console.WriteLine($"Navmesh already exists for {xblock}");
                    continue;
                }

                pending.Add(xblock);
            }
        }

        if (pending.Count == 0) {
            return;
        }

        int workers = Workers(Environment.ProcessorCount, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
        Console.WriteLine($"Building the navmesh of {pending.Count} maps, {workers} at a time...");
        Stopwatch stopwatch = Stopwatch.StartNew();
        var failed = new ConcurrentBag<string>();
        // One map per step: a large one must not keep the small ones behind it waiting.
        Parallel.ForEach(Partitioner.Create(pending, EnumerablePartitionerOptions.NoBuffering), new ParallelOptions { MaxDegreeOfParallelism = workers }, xblock => {
            var mapper = new NavMeshMapper(input);
            xBlockParser.ParseMap(xblock, entities => mapper.GenerateNavMesh(xblock, entities));
            if (!mapper.built) {
                failed.Add(xblock);
            }
        });
        List<string> notBuilt = failed.Order(StringComparer.Ordinal).ToList();
        Console.WriteLine($"Built the navmesh of {pending.Count - notBuilt.Count} maps in {stopwatch.Elapsed.TotalSeconds:0} s");
        if (notBuilt.Count > 0) {
            Console.WriteLine($"Navmesh not built for {notBuilt.Count} of {pending.Count} maps (an existing navmesh of these is from older input): {string.Join(' ', notBuilt)}");
        }
    }

    // The maps without a navmesh file in the folder, in the order given.
    internal static List<string> Missing(IEnumerable<string> xBlocks, string folder) {
        return xBlocks.Where(xblock => !System.IO.File.Exists(Path.Combine(folder, $"{xblock}.navmesh"))).ToList();
    }

    // The file has its name only once it is whole: a run that is stopped while it writes leaves no part of a navmesh
    // that the next one takes for a finished map (Missing).
    internal static void WriteWhole(string path, Action<Stream> write) {
        string part = path + ".part";
        using (var stream = new FileStream(part, FileMode.Create, FileAccess.Write)) {
            write(stream);
        }
        System.IO.File.Move(part, path, overwrite: true);
    }

    // How many maps are built at a time. The ingest holds about 8 GB when it gets here, the system and the database want
    // some too, and a map takes up to 2 GB (six at a time stayed within 16 GB in all). The largest maps take more and are
    // built one after the other (BigMapTurn).
    internal static int Workers(int processors, long memory) {
        const long gigabyte = 1L << 30;
        return (int) Math.Clamp((memory - 12 * gigabyte) / (2 * gigabyte), 1, Math.Max(1, processors));
    }

    // The xblock names the full parse visits: every "xblock/<name>.xblock" entry of the exported archive.
    private static IEnumerable<string> XBlockNames(M2dReader reader) {
        return reader.Files
            .Where(file => file.Name.StartsWith("xblock/", StringComparison.OrdinalIgnoreCase)
                           && file.Name.EndsWith(".xblock", StringComparison.OrdinalIgnoreCase))
            .Select(file => Path.GetFileNameWithoutExtension(file.Name))
            .Distinct()
            .Order(StringComparer.Ordinal);
    }

    private void GenerateNavMesh(string xblock, IEnumerable<IMapEntity> entities) {
        mapLlids.Clear();
        fileLines.Clear(); // debug lines of one map only (they grew over every map of a full rebuild)

        // bounds of every trigger mesh's baked geometry (NavMeshWallTops disables the tops of the wall-type ones)
        List<(RcVec3f Min, RcVec3f Max)> triggerMeshBoxes = [];

        Stopwatch stopwatch = Stopwatch.StartNew();
        Console.WriteLine($"Parsing {xblock}...");

        List<float>? verts = [];
        List<int>? tris = [];
        List<int>? areas = [];
        int vertCount = 0;
        int triCount = 0;
        foreach (IMapEntity entity in entities) {
            // Only consider entities with 'doesMakeTOK: true'
            if (entity is not IMS2PathEngineTOK { doesMakeTOK: true }) {
                continue;
            }

            NifDocument? document = null;
            if (entity is IMesh mesh) {
                document = GetMeshNifDocument(mesh);
            }

            if (entity is not IPlaceable placeable) {
                continue;
            }

            // The collision's own transform (position, rotation and placement scale), so the navmesh and the server's
            // collision place every entity alike. A prop placed at scale 2 was baked at scale 1 before.
            Transform transform = new();
            MapColliders.EntityTransform(placeable, transform);

            transform.Transformation *= DotRecastHelper.MapRotation;

            bool isFluid = false;
            int firstVert = verts.Count;

            if (entity is IPhysXWhitebox whitebox) {
                GenerateCube(whitebox, transform, verts, tris, areas);
            } else if (entity is IMS2MapProperties mapProperties) {
                if (mapProperties.CubeType == "Fluid") {
                    isFluid = true;
                }
                // The GeneratePhysX box is not scaled and turns about Z only, as in the client and the server's collision.
                var cube = new Transform { Transformation = MapColliders.GeneratedBoxTransform(placeable) * DotRecastHelper.MapRotation };
                GenerateCube(mapProperties, cube, verts, tris, areas);
            }

            foreach (NiPhysXProp prop in document?.PhysXProps ?? []) {
                if (prop.Snapshot == null) continue;

                foreach (NiPhysXActorDesc actor in prop.Snapshot.Actors) {
                    foreach (NiPhysXShapeDesc shape in actor.ShapeDescriptions) {
                        if (shape.Mesh == null) continue;

                        PhysXMesh physXMesh = new PhysXMesh(shape.Mesh.MeshData);

                        Matrix4x4 scale = Matrix4x4.CreateScale(prop.PhysXToWorldScale);
                        Matrix4x4 matrix = shape.LocalPose * actor.Poses[0] * scale * transform.Transformation;

                        AddPhysxShape(verts, tris, areas, physXMesh, matrix, isFluid);
                    }
                }
            }

            if (entity is IMS2TriggerMesh && verts.Count > firstVert) {
                triggerMeshBoxes.Add(Bounds(verts, firstVert));
            }
        }

        if (verts.Count == 0 || tris.Count == 0) {
            stopwatch.Stop();
            Console.WriteLine($"No mesh data found for {xblock} in {stopwatch.ElapsedMilliseconds}ms");
            return;
        }

        // Used for debugging
        // CreateObjFile(xblock);

        vertCount = verts.Count / 3;
        triCount = tris.Count / 3;
        InputGeomProvider geomProvider = new InputGeomProvider(verts, tris);

        RcNavMeshBuildSettings settings = DotRecastHelper.NavMeshBuildSettings;

        RcConfig config = CreateRcConfig(settings, SampleAreaModifications.SAMPLE_AREAMOD_WALKABLE);

        RcBuilderConfig bcfg = new RcBuilderConfig(config, geomProvider.GetMeshBoundsMin(), geomProvider.GetMeshBoundsMax());

        // Several gigabytes each, so never two of them at once; the smaller ones go on beside it.
        bool big = (long) bcfg.width * bcfg.height >= BigMapCells;
        if (big) {
            BigMapTurn.Wait();
        }

        string step = "heightfield";
        try {
            RcContext ctx = new RcContext();

            RcHeightfield? solid = BuildSolidHeightfield(tris, areas, geomProvider, bcfg, ctx);

            // The triangle lists are only read by the rasterizer (and by the failure line below, which keeps the counts).
            verts = null;
            tris = null;
            areas = null;

            step = "recast";
            // Only the poly meshes are read afterwards: the solid and compact heightfields and the contours are not kept.
            RcBuilderResult results = BuildRecast(ctx, bcfg.tileX, bcfg.tileZ, geomProvider, bcfg.cfg, ref solid);

            if (results.Mesh == null) {
                return;
            }

            RcJumpLinkBuilderTool jumpLinkBuilder = new();
            RcJumpLinkBuilderToolConfig jumpLinkBuilderConfig = new() {
                buildOffMeshConnections = true,
                buildTypes = JumpLinkType.EDGE_JUMP_BIT,
                groundTolerance = 1.5f,
                edgeJumpEndDistance = 1.5f,
                edgeJumpHeight = 2f,
                edgeJumpDownMaxHeight = 1f,
                edgeJumpUpMaxHeight = 2f,
            };

            // Off: the jump link builder samples results.SolidHeightfiled, which BuildRecast does not keep (it is null here),
            // so turning this on also needs BuildRecast to return the solid heightfield.
            // jumpLinkBuilder.Build(geomProvider, settings, [results], jumpLinkBuilderConfig);

            step = "mesh data";
            DtMeshData? meshData = BuildMeshData(geomProvider, config.Cs, config.Ch, config.WalkableHeightWorld, config.WalkableRadiusWorld, config.WalkableClimbWorld, results);
            if (meshData == null) {
                return;
            }

            int wallTops = NavMeshWallTops.Disable(meshData, triggerMeshBoxes);
            if (wallTops > 0) {
                Console.WriteLine($"{xblock}: {wallTops} navmesh polys on top of wall-type trigger meshes disabled");
            }

            step = "navmesh";
            DtNavMesh? navMesh = BuildNavMesh(meshData, DotRecastHelper.VERTS_PER_POLY);
            if (navMesh == null) {
                return;
            }

            if (inMemory) {
                baked = navMesh;
                built = true;
                Console.WriteLine($"Baked navmesh for {xblock} in {stopwatch.ElapsedMilliseconds}ms");
                return;
            }

            step = "write";
            string navmeshFilePath = Path.Combine(Paths.NAVMESH_DIR, $"{xblock}.navmesh");

            WriteWhole(navmeshFilePath, stream => {
                using BinaryWriter bw = new BinaryWriter(stream);
                new DtMeshSetWriter().Write(bw, navMesh, RcByteOrder.LITTLE_ENDIAN, true);
            });

            NavmeshHash.WriteHash(xblock);
            input.Write(xblock, mapLlids);
            built = true;

            stopwatch.Stop();
            Console.WriteLine($"Generated navmesh for {xblock} in {stopwatch.ElapsedMilliseconds}ms");
            return;
        } catch (Exception ex) {
            stopwatch.Stop();
            // One line: the step that failed, the map's size, the exception and its frames.
            string frames = string.Join(" <- ", (ex.StackTrace ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(8));
            Console.WriteLine($"Failed to generate navmesh for {xblock} in step '{step}' ({vertCount} verts, {triCount} tris) due to {ex.GetType().Name}: {ex.Message} [{frames}]");
            return;
        } finally {
            if (big) {
                BigMapTurn.Release();
            }
        }
    }

    private static (RcVec3f Min, RcVec3f Max) Bounds(List<float> verts, int first) {
        var min = new RcVec3f(float.MaxValue, float.MaxValue, float.MaxValue);
        var max = new RcVec3f(float.MinValue, float.MinValue, float.MinValue);
        for (int i = first; i + 2 < verts.Count; i += 3) {
            min = RcVec3f.Min(min, new RcVec3f(verts[i], verts[i + 1], verts[i + 2]));
            max = RcVec3f.Max(max, new RcVec3f(verts[i], verts[i + 1], verts[i + 2]));
        }
        return (min, max);
    }

    private NifDocument? GetMeshNifDocument(IMesh mesh) {
        if (string.IsNullOrEmpty(mesh.NifAsset)) {
            return null;
        }

        if (!mesh.NifAsset.StartsWith("urn:llid")) {
            Console.WriteLine($"Invalid asset: {mesh.NifAsset} for {mesh.ModelName}");
            return null;
        }

        uint llid = Convert.ToUInt32(mesh.NifAsset.Substring(mesh.NifAsset.LastIndexOf(':') + 1, 8), 16);
        mapLlids.Add(llid);
        if (!NifParserHelper.nifDocuments.TryGetValue(llid, out NifDocument? document)) {
            Console.WriteLine($"Failed to find asset: {mesh.NifAsset} for {mesh.ModelName}");
        }

        return document;
    }

    private static RcConfig CreateRcConfig(RcNavMeshBuildSettings settings, RcAreaModification walkableAreaMod) {
        return new RcConfig(
            partitionType: (RcPartition) settings.partitioning,
            cellSize: settings.cellSize,
            cellHeight: settings.cellHeight,
            agentMaxSlope: settings.agentMaxSlope,
            agentHeight: settings.agentHeight,
            agentRadius: settings.agentRadius,
            agentMaxClimb: settings.agentMaxClimb,
            regionMinSize: settings.minRegionSize,
            regionMergeSize: settings.mergedRegionSize,
            edgeMaxLen: settings.edgeMaxLen,
            edgeMaxError: settings.edgeMaxError,
            vertsPerPoly: settings.vertsPerPoly,
            detailSampleDist: settings.detailSampleDist,
            detailSampleMaxError: settings.detailSampleMaxError,
            filterLowHangingObstacles: settings.filterLowHangingObstacles,
            filterLedgeSpans: settings.filterLedgeSpans,
            filterWalkableLowHeightSpans: settings.filterWalkableLowHeightSpans,
            walkableAreaMod: walkableAreaMod,
            buildMeshDetail: true
        );
    }

    // The stages of RcBuilder.Build(keepInterResults: false), in the same order with the same inputs (the poly mesh is the same).
    // RcBuilder.Build keeps the solid heightfield alive until it returns, so on the largest maps it sat next to the compact
    // heightfield, the regions and the contours; here the solid heightfield is released as soon as the compact one exists,
    // the contours as soon as the poly mesh exists.
    private static RcBuilderResult BuildRecast(RcContext ctx, int tileX, int tileZ, IInputGeomProvider geom, RcConfig cfg, ref RcHeightfield? solid) {
        RcHeightfield hf = solid ?? throw new ArgumentNullException(nameof(solid));
        if (cfg.FilterLowHangingObstacles) {
            RcFilters.FilterLowHangingWalkableObstacles(ctx, cfg.WalkableClimb, hf);
        }
        if (cfg.FilterLedgeSpans) {
            RcFilters.FilterLedgeSpans(ctx, cfg.WalkableHeight, cfg.WalkableClimb, hf);
        }
        if (cfg.FilterWalkableLowHeightSpans) {
            RcFilters.FilterWalkableLowHeightSpans(ctx, cfg.WalkableHeight, hf);
        }

        long cells = (long) hf.width * hf.height;
        if (cells >= BigMapCells) {
            // What the rasterization left behind (triangle and span temporaries) goes before the compact
            // heightfield is built next to the solid one.
            GC.Collect(2, GCCollectionMode.Forced, true, true);
        }
        RcCompactHeightfield chf = RcCompacts.BuildCompactHeightfield(ctx, cfg.WalkableHeight, cfg.WalkableClimb, hf);
        hf = null!;
        solid = null;
        if (cells >= BigMapCells) {
            // The solid heightfield (about 4 GB on the largest maps) is garbage now; the collector would
            // otherwise leave it until the heap is much larger than the build needs.
            GC.Collect(2, GCCollectionMode.Forced, true, true);
        }

        RcAreas.ErodeWalkableArea(ctx, cfg.WalkableRadius, chf);
        foreach (RcConvexVolume volume in geom.ConvexVolumes()) {
            RcAreas.MarkConvexPolyArea(ctx, volume.verts, volume.hmin, volume.hmax, volume.areaMod, chf);
        }

        if (cfg.Partition == RcPartitionType.WATERSHED.Value) {
            RcRegions.BuildDistanceField(ctx, chf);
            RcRegions.BuildRegions(ctx, chf, cfg.MinRegionArea, cfg.MergeRegionArea);
        } else if (cfg.Partition == RcPartitionType.MONOTONE.Value) {
            RcRegions.BuildRegionsMonotone(ctx, chf, cfg.MinRegionArea, cfg.MergeRegionArea);
        } else {
            RcRegions.BuildLayerRegions(ctx, chf, cfg.MinRegionArea);
        }

        RcContourSet? contours = RcContours.BuildContours(ctx, chf, cfg.MaxSimplificationError, cfg.MaxEdgeLen, 1);
        RcPolyMesh mesh = RcMeshs.BuildPolyMesh(ctx, contours, cfg.MaxVertsPerPoly);
        contours = null;
        RcPolyMeshDetail? meshDetail = cfg.BuildMeshDetail
            ? RcMeshDetails.BuildPolyMeshDetail(ctx, mesh, chf, cfg.DetailSampleDist, cfg.DetailSampleMaxError)
            : null;
        return new RcBuilderResult(tileX, tileZ, null, null, null, mesh, meshDetail, ctx);
    }

    private static RcHeightfield BuildSolidHeightfield(List<int> tris, List<int> areas, InputGeomProvider geomProvider, RcBuilderConfig bcfg, RcContext ctx) {
        // Allocate voxel heightfield where we rasterize our input data to.
        RcHeightfield solid = new RcHeightfield(bcfg.width, bcfg.height, bcfg.bmin, bcfg.bmax, bcfg.cfg.Cs, bcfg.cfg.Ch, bcfg.cfg.BorderSize);

        foreach (RcTriMesh geom in geomProvider.Meshes()) {
            float[] vertices = geom.GetVerts();

            int[] triangles = geom.GetTris();

            int numTriangles = triangles.Length / 3;
            int[] array = CalculateAreasFlags(tris, areas, bcfg.cfg, vertices, numTriangles);

            RcRasterizations.RasterizeTriangles(ctx, vertices, triangles, array, numTriangles, solid, bcfg.cfg.WalkableClimb);
        }

        return solid;
    }

    // Find triangles which are walkable based on their slope and rasterize them.
    // Also check if the triangle is water and mark it as non-walkable.
    private static int[] CalculateAreasFlags(List<int> tris, List<int> areas, RcConfig cfg, float[] verts2, int ntris) {
        int[] array = areas.ToArray();
        float num = MathF.Cos(cfg.WalkableSlopeAngle / 180f * MathF.PI);
        RcVec3f norm = default;
        for (int i = 0; i < ntris; i++) {
            // Skip water triangles.
            if ((array[i] & SampleAreaModifications.SAMPLE_POLYAREA_TYPE_WATER) != 0) {
                array[i] = 0;
                continue;
            }

            int num2 = i * 3;
            RcRecast.CalcTriNormal(verts2, tris[num2], tris[num2 + 1], tris[num2 + 2], ref norm);
            if (norm.Y > num) {
                array[i] = cfg.WalkableAreaMod.Apply(array[i]);
            }
        }

        return array;
    }

    private static DtMeshData? BuildMeshData(InputGeomProvider geom, float cellSize, float cellHeight, float agentHeight,
                                             float agentRadius, float agentMaxClimb, RcBuilderResult result) {
        int x = result.TileX;
        int z = result.TileZ;
        RcPolyMesh pmesh = result.Mesh;
        RcPolyMeshDetail dmesh = result.MeshDetail;
        DtNavMeshCreateParams option = new();
        for (int i = 0; i < pmesh.npolys; ++i) {
            pmesh.flags[i] = 1;
        }

        option.verts = pmesh.verts;
        option.vertCount = pmesh.nverts;
        option.polys = pmesh.polys;
        option.polyAreas = pmesh.areas;
        option.polyFlags = pmesh.flags;
        option.polyCount = pmesh.npolys;
        option.nvp = pmesh.nvp;
        if (dmesh != null) {
            option.detailMeshes = dmesh.meshes;
            option.detailVerts = dmesh.verts;
            option.detailVertsCount = dmesh.nverts;
            option.detailTris = dmesh.tris;
            option.detailTriCount = dmesh.ntris;
        }

        option.walkableHeight = agentHeight;
        option.walkableRadius = agentRadius;
        option.walkableClimb = agentMaxClimb;
        option.bmin = pmesh.bmin;
        option.bmax = pmesh.bmax;
        option.cs = cellSize;
        option.ch = cellHeight;
        option.buildBvTree = true;

        List<RcOffMeshConnection> offMeshConnections = geom.GetOffMeshConnections();
        option.offMeshConCount = offMeshConnections.Count;
        option.offMeshConVerts = new float[option.offMeshConCount * 6];
        option.offMeshConRad = new float[option.offMeshConCount];
        option.offMeshConDir = new int[option.offMeshConCount];
        option.offMeshConAreas = new int[option.offMeshConCount];
        option.offMeshConFlags = new int[option.offMeshConCount];
        option.offMeshConUserID = new int[option.offMeshConCount];
        for (int i = 0; i < option.offMeshConCount; i++) {
            RcOffMeshConnection offMeshCon = offMeshConnections[i];
            for (int j = 0; j < 6; j++) {
                option.offMeshConVerts[6 * i + j] = offMeshCon.verts[j];
            }

            option.offMeshConRad[i] = offMeshCon.radius;
            option.offMeshConDir[i] = offMeshCon.bidir ? 1 : 0;
            option.offMeshConAreas[i] = offMeshCon.area;
            option.offMeshConFlags[i] = offMeshCon.flags;
        }

        option.tileX = x;
        option.tileZ = z;
        DtMeshData? dtMeshData = DtNavMeshBuilder.CreateNavMeshData(option);
        if (dtMeshData != null) {
            return DemoNavMeshBuilder.UpdateAreaAndFlags(dtMeshData);
        }

        return null;
    }

    private static DtNavMesh? BuildNavMesh(DtMeshData meshData, int vertsPerPoly) {
        DtNavMesh navMesh = new();
        DtStatus status = navMesh.Init(meshData, vertsPerPoly, 0);
        if (status.Failed()) {
            return null;
        }
        return navMesh;
    }

    public static DtMeshData UpdateAreaAndFlags(DtMeshData meshData) {
        // Update poly flags from areas.
        for (int i = 0; i < meshData.polys.Length; ++i) {
            int area = meshData.polys[i].GetArea();
            if (area is SampleAreaModifications.SAMPLE_POLYAREA_TYPE_WALKABLE) {
                meshData.polys[i].SetArea(SampleAreaModifications.SAMPLE_POLYAREA_TYPE_GROUND);
            }

            if (area is SampleAreaModifications.SAMPLE_POLYAREA_TYPE_GROUND
                or SampleAreaModifications.SAMPLE_POLYAREA_TYPE_GRASS
                or SampleAreaModifications.SAMPLE_POLYAREA_TYPE_ROAD) {
                meshData.polys[i].flags = SampleAreaModifications.SAMPLE_POLYFLAGS_WALK;
            } else if (area is SampleAreaModifications.SAMPLE_POLYAREA_TYPE_WATER) {
                meshData.polys[i].flags = SampleAreaModifications.SAMPLE_POLYFLAGS_SWIM;
            } else if (area is SampleAreaModifications.SAMPLE_POLYAREA_TYPE_DOOR) {
                meshData.polys[i].flags = SampleAreaModifications.SAMPLE_POLYFLAGS_DOOR;
            }
        }

        return meshData;
    }

    private void GenerateCube(IMS2MapProperties mapProperties, Transform transform, List<float> verts, List<int> tris, List<int> areas) {
        if (!mapProperties.GeneratePhysX) {
            return;
        }

        Vector3 generatePhysXDimension = mapProperties.GeneratePhysXDimension * (1 / 1.5f);
        if (generatePhysXDimension == Vector3.Zero) {
            generatePhysXDimension = new Vector3(100f, 100f, 100f);
        }

        GenerateCube(generatePhysXDimension, Vector3.Zero, transform, verts, tris, areas);
    }

    private void GenerateCube(IPhysXWhitebox physXWhitebox, Transform transform, List<float> verts, List<int> tris, List<int> areas) {
        Vector3 offset = new Vector3(0, 0, -0.5f * physXWhitebox.ShapeDimensions.Z);
        GenerateCube(physXWhitebox.ShapeDimensions, offset, transform, verts, tris, areas);
    }

    private void GenerateCube(Vector3 size, Vector3 offset, Transform transform, List<float> verts, List<int> tris, List<int> areas) {
        Matrix4x4 matrix = Matrix4x4.CreateScale(size) * Matrix4x4.CreateTranslation(offset) * transform.Transformation;

        int currentVerticeCount = verts.Count / 3;

        foreach (Vector3 vertex in vertexBuffer) {
            Vector3 transformed = Vector3.Transform(vertex, matrix);
            verts.AddRange([transformed.X, transformed.Y, transformed.Z]);
            if (DumpObj) {
                fileLines.Add($"v {transformed.X} {transformed.Y} {transformed.Z}");
            }
        }

        for (int i = 0; i < indexBuffer.Count; i += 3) {
            tris.AddRange([indexBuffer[i] + currentVerticeCount, indexBuffer[i + 1] + currentVerticeCount, indexBuffer[i + 2] + currentVerticeCount]);
            if (DumpObj) {
                fileLines.Add($"f {indexBuffer[i] + 1 + currentVerticeCount} {indexBuffer[i + 1] + 1 + currentVerticeCount} {indexBuffer[i + 2] + 1 + currentVerticeCount}");
            }
            areas.Add(0);
        }
    }

    private void AddPhysxShape(List<float> verts, List<int> tris, List<int> areas, PhysXMesh physXMesh, Matrix4x4 matrix, bool isFluid) {
        int currentVerticeCount = verts.Count / 3;

        List<Vector3> vertexBuffer2 = [];

        List<int> indexBuffer2 = [];

        Vector3 offset = new Vector3(0, 0.125f, 0.0f);

        foreach (Vector3 vertex in physXMesh.Vertices) {
            Vector3 transformed = Vector3.Transform(vertex, matrix);
            verts.AddRange([transformed.X, transformed.Y, transformed.Z]);
            if (DumpObj) {
                fileLines.Add($"v {transformed.X} {transformed.Y} {transformed.Z}");
            }
        }

        foreach (PhysXMeshFace face in physXMesh.Faces) {
            tris.AddRange([(int) face.Vert0 + currentVerticeCount, (int) face.Vert1 + currentVerticeCount, (int) face.Vert2 + currentVerticeCount]);
            if (DumpObj) {
                fileLines.Add($"f {face.Vert0 + 1 + currentVerticeCount} {face.Vert1 + 1 + currentVerticeCount} {face.Vert2 + 1 + currentVerticeCount}");
            }

            if (isFluid) {
                areas.Add(SampleAreaModifications.SAMPLE_POLYAREA_TYPE_WATER);
            } else {
                areas.Add(0);
            }

            Vector3 vert0 = Vector3.Transform(physXMesh.Vertices[(int) face.Vert0], matrix);
            Vector3 vert1 = Vector3.Transform(physXMesh.Vertices[(int) face.Vert1], matrix);
            Vector3 vert2 = Vector3.Transform(physXMesh.Vertices[(int) face.Vert2], matrix);

            Vector3 normal = Vector3.Cross(vert1 - vert0, vert2 - vert0);
            normal = Vector3.Normalize(normal);

            if (normal.Y >= -Math.Cos(Math.PI / 2)) {
                continue;
            }

            int faceStart = vertexBuffer2.Count + (verts.Count / 3);
            upsidedownFaces.Add(faceStart);

            indexBuffer2.AddRange([faceStart, faceStart + 1, faceStart + 2]);
            vertexBuffer2.AddRange([vert0 + offset, vert1 + offset, vert2 + offset]);
        }

        foreach (Vector3 vertex in vertexBuffer2) {
            verts.AddRange([vertex.X, vertex.Y, vertex.Z]);
            if (DumpObj) {
                fileLines.Add($"v {vertex.X} {vertex.Y} {vertex.Z}");
            }
        }

        for (int i = 0; i < indexBuffer2.Count; i += 3) {
            tris.AddRange([indexBuffer2[i], indexBuffer2[i + 1], indexBuffer2[i + 2]]);
            if (DumpObj) {
                fileLines.Add($"f {indexBuffer2[i] + 1} {indexBuffer2[i + 1] + 1} {indexBuffer2[i + 2] + 1}");
            }
            if (isFluid) {
                areas.Add(SampleAreaModifications.SAMPLE_POLYAREA_TYPE_WATER);
            } else {
                areas.Add(0);
            }
        }
    }

    // used for debugging
    private void CreateObjFile(string xblock) {
        // create a new file if it doesn't exist
        if (System.IO.File.Exists($"{xblock}.obj")) {
            System.IO.File.Delete($"{xblock}.obj");
        }

        var file = System.IO.File.Create($"{xblock}.obj");
        using StreamWriter streamWriter = new StreamWriter(file);
        foreach (string line in fileLines) {
            streamWriter.WriteLine(line);
        }
        streamWriter.Close();
        fileLines.Clear();
    }

    #region TileMesh configuration
    // tiling configuration
    //     var config = new RcConfig(
    //             useTiles: true,
    //             tileSizeX: TileSize,
    //             tileSizeZ: TileSize,
    //             borderSize: RcConfig.CalcBorder(0.3f, CellSize),
    //             partition: RcPartition.WATERSHED,
    //             cellSize: CellSize,
    //             cellHeight: CellSize,
    //             agentMaxSlope: 47f, // generally 45 degrees, but we add a bit more to account for floating point errors
    //             agentMaxClimb: 0.7f,
    //             agentHeight: 1.4f, // approximation of character height
    //             agentRadius: 0.3f, // approximation of character radius
    //             minRegionArea: 8 * 8 * CellSize * CellSize,
    //             mergeRegionArea: 20 * 20 * CellSize * CellSize,
    //             edgeMaxLen: 12.0f,
    //             edgeMaxError: 1.3f,
    //             vertsPerPoly: VertsPerPoly,
    //             detailSampleDist: 6.0f,
    //             detailSampleMaxError: 1.0f,
    //             filterLowHangingObstacles: true,
    //             filterLedgeSpans: true,
    //             filterWalkableLowHeightSpans: true,
    //             walkableAreaMod: new RcAreaModification(0x3f),
    //             buildMeshDetail: true
    //         );

    //         try {
    //             RcBuilder rcBuilder = new();
    //     List<RcBuilderResult> results = rcBuilder.BuildTiles(geomProvider, config, true, true, Environment.ProcessorCount + 1, Task.Factory);

    //     List<DtMeshData> tileMeshData = BuildMeshData(geomProvider, config.Cs, config.Ch, config.WalkableHeightWorld, config.WalkableRadiusWorld, config.WalkableClimbWorld, results);
    //     DtNavMesh tileNavMesh = BuildNavMesh(geomProvider, tileMeshData, config.Cs, TileSize, VertsPerPoly);

    //     string navmeshFilePath = $"navmeshes/{xblock}.navmesh";

    //             using var fs = new FileStream(navmeshFilePath, FileMode.Create, FileAccess.Write);
    //             using var bw = new BinaryWriter(fs);

    // DtMeshSetWriter writer = new();
    // writer.Write(bw, tileNavMesh, RcByteOrder.LITTLE_ENDIAN, true);
    //         } catch (Exception ex) {
    //             Console.WriteLine($"Failed to generate navmesh for {xblock} due to {ex.Message}");
    // return;
    //         }
    // public static List<DtMeshData> BuildMeshData(IInputGeomProvider geom, float cellSize, float cellHeight, float agentHeight,
    //        float agentRadius, float agentMaxClimb, IList<RcBuilderResult> results) {
    //     List<DtMeshData> meshData = [];
    //     foreach (RcBuilderResult result in results) {
    //         int x = result.TileX;
    //         int z = result.TileZ;
    //         RcPolyMesh pmesh = result.Mesh;
    //         RcPolyMeshDetail dmesh = result.MeshDetail;
    //         DtNavMeshCreateParams option = new();
    //         for (int i = 0; i < pmesh.npolys; ++i) {
    //             pmesh.flags[i] = 1;
    //         }

    //         option.verts = pmesh.verts;
    //         option.vertCount = pmesh.nverts;
    //         option.polys = pmesh.polys;
    //         option.polyAreas = pmesh.areas;
    //         option.polyFlags = pmesh.flags;
    //         option.polyCount = pmesh.npolys;
    //         option.nvp = pmesh.nvp;
    //         if (dmesh != null) {
    //             option.detailMeshes = dmesh.meshes;
    //             option.detailVerts = dmesh.verts;
    //             option.detailVertsCount = dmesh.nverts;
    //             option.detailTris = dmesh.tris;
    //             option.detailTriCount = dmesh.ntris;
    //         }

    //         option.walkableHeight = agentHeight;
    //         option.walkableRadius = agentRadius;
    //         option.walkableClimb = agentMaxClimb;
    //         option.bmin = pmesh.bmin;
    //         option.bmax = pmesh.bmax;
    //         option.cs = cellSize;
    //         option.ch = cellHeight;
    //         option.buildBvTree = true;

    //         // TODO: Off-mesh connections
    //         // var offMeshConnections = geom.GetOffMeshConnections();
    //         // option.offMeshConCount = offMeshConnections.Count;
    //         // option.offMeshConVerts = new float[option.offMeshConCount * 6];
    //         // option.offMeshConRad = new float[option.offMeshConCount];
    //         // option.offMeshConDir = new int[option.offMeshConCount];
    //         // option.offMeshConAreas = new int[option.offMeshConCount];
    //         // option.offMeshConFlags = new int[option.offMeshConCount];
    //         // option.offMeshConUserID = new int[option.offMeshConCount];
    //         // for (int i = 0; i < option.offMeshConCount; i++) {
    //         //     RcOffMeshConnection offMeshCon = offMeshConnections[i];
    //         //     for (int j = 0; j < 6; j++) {
    //         //         option.offMeshConVerts[6 * i + j] = offMeshCon.verts[j];
    //         //     }

    //         //     option.offMeshConRad[i] = offMeshCon.radius;
    //         //     option.offMeshConDir[i] = offMeshCon.bidir ? 1 : 0;
    //         //     option.offMeshConAreas[i] = offMeshCon.area;
    //         //     option.offMeshConFlags[i] = offMeshCon.flags;
    //         //     // option.offMeshConUserID[i] = offMeshCon.userId;
    //         // }

    //         option.tileX = x;
    //         option.tileZ = z;
    //         var dtMeshData = DtNavMeshBuilder.CreateNavMeshData(option);
    //         if (dtMeshData != null) {
    //             meshData.Add(DemoNavMeshBuilder.UpdateAreaAndFlags(dtMeshData));
    //         }
    //     }

    //     return meshData;
    // }

    // public static DtNavMesh BuildNavMesh(IInputGeomProvider geom, List<DtMeshData> meshData, float cellSize, int tileSize, int vertsPerPoly) {
    //     DtNavMeshParams navMeshParams = new() {
    //         orig = geom.GetMeshBoundsMin(),
    //         tileWidth = tileSize * cellSize,
    //         tileHeight = tileSize * cellSize,

    //         maxTiles = GetMaxTiles(geom, cellSize, tileSize),
    //         maxPolys = GetMaxPolysPerTile(geom, cellSize, tileSize)
    //     };

    //     DtNavMesh navMesh = new();
    //     navMesh.Init(navMeshParams, vertsPerPoly);
    //     meshData.ForEach(md => navMesh.AddTile(md, 0, 0, out long _));
    //     return navMesh;
    // }
    // public static int GetMaxTiles(IInputGeomProvider geom, float cellSize, int tileSize) {
    //     int tileBits = GetTileBits(geom, cellSize, tileSize);
    //     return 1 << tileBits;
    // }

    // public static int GetMaxPolysPerTile(IInputGeomProvider geom, float cellSize, int tileSize) {
    //     int polyBits = 22 - GetTileBits(geom, cellSize, tileSize);
    //     return 1 << polyBits;
    // }

    // private static int GetTileBits(IInputGeomProvider geom, float cellSize, int tileSize) {
    //     RcRecast.CalcGridSize(geom.GetMeshBoundsMin(), geom.GetMeshBoundsMax(), cellSize, out int gw, out int gh);
    //     int tw = (gw + tileSize - 1) / tileSize;
    //     int th = (gh + tileSize - 1) / tileSize;
    //     int tileBits = Math.Min(DtUtils.Ilog2(DtUtils.NextPow2(tw * th)), 14);
    //     return tileBits;
    // }
    #endregion
}
