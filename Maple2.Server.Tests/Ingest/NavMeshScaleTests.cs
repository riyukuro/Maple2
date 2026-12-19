using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Io;
using Maple2.File.Flat;
using Maple2.File.Flat.maplestory2library;
using Maple2.File.Flat.standardmodellibrary;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.File.IO.Nif;
using Maple2.File.Parser.MapXBlock;
using Maple2.Server.Game.Manager.Field;
using Maple2.Tools;
using Maple2.Tools.DotRecast;

namespace Maple2.Server.Tests.Ingest;

// The navmesh bake places each entity's collision with its placement scale, as the server's collision does
// (MapColliders.EntityTransform). On Blaknov No. 2: Cargo Car (02010086) the roof the steamorbs and arcrollers spawn on
// is made of PhysX props placed at scale 2: baked at scale 1 the roof was half as tall (top at 1655 instead of 1800),
// and the crowd agent put those mobs on that poly, inside the car.
// Needs MS2_DATA_FOLDER (the client's Data folder): the test calls Assert.Ignore without it, so CI does not run it. It
// bakes the map into the tree's navmesh folder and puts back the files that were there before.
[NonParallelizable]
public class NavMeshScaleTests {
    private const string CARGO_CAR = "02010086_bf";
    private static readonly int[] RoofSpawns = [162, 163, 164, 166, 167];

    [Test]
    public void ScaledRoofPropsBakeAtTheirStandHeight() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Resource/Exported.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a client Data folder");
        }

        if (NifParserHelper.nifDocuments.Count == 0) {
            NifParserHelper.ParseNif([
                new PrefixedM2dReader("/library/", Path.Combine(root, "Resource/Library.m2d")),
                new PrefixedM2dReader("/model/map/", Path.Combine(root, "Resource/Model/Map.m2d")),
                new PrefixedM2dReader("/model/effect/", Path.Combine(root, "Resource/Model/Effect.m2d")),
                new PrefixedM2dReader("/model/camera/", Path.Combine(root, "Resource/Model/Camera.m2d")),
                new PrefixedM2dReader("/model/tool/", Path.Combine(root, "Resource/Model/Tool.m2d")),
                new PrefixedM2dReader("/model/item/", Path.Combine(root, "Resource/Model/Item.m2d")),
                new PrefixedM2dReader("/model/npc/", Path.Combine(root, "Resource/Model/Npc.m2d")),
                new PrefixedM2dReader("/model/path/", Path.Combine(root, "Resource/Model/Path.m2d")),
                new PrefixedM2dReader("/model/character/", Path.Combine(root, "Resource/Model/Character.m2d")),
                new PrefixedM2dReader("/model/textures/", Path.Combine(root, "Resource/Model/Textures.m2d")),
            ]);
        }

        string exported = Path.Combine(root, "Resource/Exported.m2d");
        XBlockParser parser = ExportedXBlocks.Parser(exported);
        IMapEntity[]? entities = null;
        parser.ParseMap(CARGO_CAR, map => entities = map.ToArray());
        Assert.That(entities, Is.Not.Null.And.Not.Empty);

        string[] files = [
            Path.Combine(Paths.NAVMESH_DIR, $"{CARGO_CAR}.navmesh"),
            Path.Combine(Paths.NAVMESH_HASH_DIR, $"{CARGO_CAR}-hash"),
            Path.Combine(Paths.NAVMESH_INPUT_DIR, $"{CARGO_CAR}-input"),
        ];
        byte[]?[] kept = files.Select(file => System.IO.File.Exists(file) ? System.IO.File.ReadAllBytes(file) : null).ToArray();
        DtNavMesh navMesh;
        try {
            // Without the navmesh file the mapper builds the map again, whatever its hash and input say.
            System.IO.File.Delete(files[0]);
            _ = new NavMeshMapper([CARGO_CAR], new M2dReader(exported), parser);
            Assert.That(System.IO.File.Exists(files[0]), Is.True, "the bake wrote no navmesh");
            using FileStream stream = System.IO.File.OpenRead(files[0]);
            navMesh = new DtMeshSetReader().Read(new BinaryReader(stream), DotRecastHelper.VERTS_PER_POLY);
        } finally {
            for (int i = 0; i < files.Length; i++) {
                if (kept[i] is { } bytes) {
                    System.IO.File.WriteAllBytes(files[i], bytes);
                } else {
                    System.IO.File.Delete(files[i]);
                }
            }
        }

        var ground = new SpawnGround(entities!);
        var query = new DtNavMeshQuery(navMesh);
        Assert.Multiple(() => {
            foreach (int id in RoofSpawns) {
                ISpawnPointNPC spawn = entities!.OfType<ISpawnPointNPC>().Single(point => point.SpawnPointID == id);
                Vector3 position = ((IPlaceable) spawn).Position;
                // The ground pass's stand height: the roof's top, from the server's collision.
                float stand = ground.Hit(position)!.Value.Z - 1;
                Assert.That(stand, Is.EqualTo(1799).Within(1), $"spawn {id} stand");

                // The poly the crowd agent puts the npc on (AgentNavigation.NearestPolyExtents).
                DtStatus status = query.FindNearestPoly(DotRecastHelper.ToNavMeshSpace(position with { Z = stand }),
                    AgentNavigation.NearestPolyExtents, Navigation.WalkFilter(), out long poly, out RcVec3f nearest, out _);
                Assert.That(status.Succeeded() && poly != 0, Is.True, $"spawn {id} has no poly");
                Assert.That(DotRecastHelper.FromNavMeshSpace(nearest).Z, Is.EqualTo(stand).Within(20), $"spawn {id} poly height");
            }
        });
    }

    // The NIF tables hold every model of the pack (about 4 GB): emptied when the test is done (SpawnGroundTests.Unload).
    [OneTimeTearDown]
    public void Unload() {
        NifParserHelper.nifDocuments.Clear();
        NifParserHelper.nifBounds.Clear();
        NifParserHelper.nxsMeshIndexMap.Clear();
        NifParserHelper.nxsMeshes.Clear();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }
}
