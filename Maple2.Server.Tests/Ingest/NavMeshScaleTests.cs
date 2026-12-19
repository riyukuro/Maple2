using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Maple2.File.Flat;
using Maple2.File.Flat.maplestory2library;
using Maple2.File.Flat.standardmodellibrary;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.File.IO.Nif;
using Maple2.File.Parser.MapXBlock;
using Maple2.Server.Game.Manager.Field;
using Maple2.Tools.DotRecast;

namespace Maple2.Server.Tests.Ingest;

// The navmesh bake places each entity's collision as the server's collision does: mesh props with their full placement
// transform (MapColliders.EntityTransform: position, rotation, scale), a cube's GeneratePhysX box unscaled and turned
// about Z only (MapColliders.GeneratedBoxTransform). On Blaknov No. 2: Cargo Car (02010086) the roof the steamorbs and
// arcrollers spawn on is made of PhysX props placed at scale 2: baked at scale 1 the roof was half as tall (top at 1655
// instead of 1800), and the crowd agent put those mobs on that poly, inside the car.
// Needs MS2_DATA_FOLDER (the client's Data folder): the tests call Assert.Ignore without it, so CI does not run them.
// The maps are baked in memory (NavMeshMapper.Bake); the tree's navmesh files are not read or written.
[NonParallelizable]
public class NavMeshScaleTests {
    private const string CARGO_CAR = "02010086_bf";
    private static readonly int[] RoofSpawns = [162, 163, 164, 166, 167];
    // An event map with a GeneratePhysX cube placed at scale 2 and a prop turned about X and Z.
    private const string EVENT_MAP = "61000008_me";
    private const string SCALED_CUBE = "30985ce129e54a0d83ea9f5fe95758da"; // MS2TriggerMesh_628, scale 2, at z 1350
    private const string TILTED_PROP = "8db52c67095842baaa47eb39b1f14f64"; // rotation (90, 0, 180), top at 1885

    private string? root;
    private readonly Dictionary<string, (IMapEntity[] Entities, DtNavMeshQuery Query, SpawnGround Ground)> baked = [];

    [OneTimeSetUp]
    public void Load() {
        string? folder = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(folder) || !System.IO.File.Exists(Path.Combine(folder, "Resource/Exported.m2d"))) {
            return;
        }
        root = folder;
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
    }

    // The NIF tables hold every model of the pack (about 4 GB): emptied when the tests are done (SpawnGroundTests.Unload).
    [OneTimeTearDown]
    public void Unload() {
        baked.Clear();
        NifParserHelper.nifDocuments.Clear();
        NifParserHelper.nifBounds.Clear();
        NifParserHelper.nxsMeshIndexMap.Clear();
        NifParserHelper.nxsMeshes.Clear();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    [Test]
    public void ScaledRoofPropsBakeAtTheirStandHeight() {
        (IMapEntity[] entities, DtNavMeshQuery query, SpawnGround ground) = Bake(CARGO_CAR);
        Assert.Multiple(() => {
            foreach (int id in RoofSpawns) {
                ISpawnPointNPC spawn = entities.OfType<ISpawnPointNPC>().Single(point => point.SpawnPointID == id);
                Vector3 position = ((IPlaceable) spawn).Position;
                // The ground pass's stand height: the roof's top, from the server's collision.
                float stand = ground.Hit(position)!.Value.Z - 1;
                Assert.That(stand, Is.EqualTo(1799).Within(1), $"spawn {id} stand");
                Assert.That(PolyHeight(query, position with { Z = stand }), Is.EqualTo(stand).Within(20), $"spawn {id} poly height");
            }
        });
    }

    // The client builds a cube's GeneratePhysX box from its dimension, position and Z rotation only
    // (CubeMapInformationService::GeneratePhysX), so a cube placed at scale 2 keeps a 300-high box: top at 1650, not 1950.
    // Baked at scale 2 the box also had a walkable top at 1950, above the floor the collision has there.
    [Test]
    public void ScaledGeneratePhysXCubeBakesUnscaled() {
        AssertTopFollowsCollision(EVENT_MAP, SCALED_CUBE, 1650, minimumPoints: 100, scaledTop: 1950);
    }

    // A prop turned about X and Z: the navmesh top lies where the collision's top is, over the whole top.
    [Test]
    public void TiltedPropBakesWhereItsCollisionIs() {
        AssertTopFollowsCollision(EVENT_MAP, TILTED_PROP, 1885, minimumPoints: 20);
    }

    // Every point of a 25-unit grid round the entity where the collision's first surface from above is the entity's top
    // must sit at that top and have a navmesh poly there; with scaledTop, no poly may lie at the top the scaled box had.
    private void AssertTopFollowsCollision(string map, string entityId, float top, int minimumPoints, float? scaledTop = null) {
        (IMapEntity[] entities, DtNavMeshQuery query, SpawnGround ground) = Bake(map);
        IMapEntity entity = entities.Single(candidate => candidate.EntityId == entityId);
        Vector3 position = ((IPlaceable) entity).Position;
        int points = 0;
        Assert.Multiple(() => {
            for (int x = -8; x <= 8; x++) {
                for (int y = -8; y <= 8; y++) {
                    var point = new Vector3(position.X + 25 * x, position.Y + 25 * y, top + 50);
                    if (ground.Hit(point) is not { } hit || hit.Source != entity) {
                        continue;
                    }
                    points++;
                    Assert.That(hit.Z, Is.EqualTo(top).Within(1), $"collision top at {point.X},{point.Y}");
                    Assert.That(PolyHeight(query, point with { Z = hit.Z }), Is.EqualTo(hit.Z).Within(20), $"poly height at {point.X},{point.Y}");
                    if (scaledTop is { } high) {
                        Assert.That(PolyHeight(query, point with { Z = high }), Is.Not.EqualTo(high).Within(20), $"poly at the scaled top at {point.X},{point.Y}");
                    }
                }
            }
        });
        Assert.That(points, Is.GreaterThanOrEqualTo(minimumPoints), "points on the entity's top");
    }

    // The height of the poly the crowd agent puts an npc on (AgentNavigation.NearestPolyExtents), NaN without one.
    private static float PolyHeight(DtNavMeshQuery query, Vector3 point) {
        DtStatus status = query.FindNearestPoly(DotRecastHelper.ToNavMeshSpace(point), AgentNavigation.NearestPolyExtents,
            Navigation.WalkFilter(), out long poly, out RcVec3f nearest, out _);
        return status.Succeeded() && poly != 0 ? DotRecastHelper.FromNavMeshSpace(nearest).Z : float.NaN;
    }

    private (IMapEntity[] Entities, DtNavMeshQuery Query, SpawnGround Ground) Bake(string map) {
        if (root == null) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a client Data folder");
        }
        if (baked.TryGetValue(map, out var done)) {
            return done;
        }

        string exported = Path.Combine(root!, "Resource/Exported.m2d");
        XBlockParser parser = ExportedXBlocks.Parser(exported);
        IMapEntity[]? entities = null;
        parser.ParseMap(map, all => entities = all.ToArray());
        Assert.That(entities, Is.Not.Null.And.Not.Empty);
        DtNavMesh? navMesh = NavMeshMapper.Bake(map, new M2dReader(exported), parser);
        Assert.That(navMesh, Is.Not.Null, $"{map}: the bake made no navmesh");

        var result = (entities!, new DtNavMeshQuery(navMesh!), new SpawnGround(entities!));
        baked[map] = result;
        return result;
    }
}
