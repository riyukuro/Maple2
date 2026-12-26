using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.File.Flat;
using Maple2.File.Flat.maplestory2library;
using Maple2.File.Flat.physxmodellibrary;
using Maple2.File.Flat.standardmodellibrary;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Metadata.FieldEntity;
using Maple2.Tools.VectorMath;

namespace Maple2.Server.Tests.Ingest;

// The transforms the server's collision, the npc ground pass and the navmesh build all place map entities with
// (MapColliders). The references are built here from single-axis rotations, so a change of the rotation order, of the
// pivot or of the scale shows up even though every caller shares the same helper.
public class MapCollidersTransformTests {
    private static readonly Vector3 Position = new(1200, -450, 1800);
    private static readonly Vector3 Rotation = new(30, 20, 60); // degrees about X, Y and Z
    private const float SCALE = 2;

    private static float Radians(float degrees) => degrees * MathF.PI / 180f;

    [Test]
    public void EntityTransformTurnsAboutZThenXThenYAndScalesAboutThePosition() {
        Matrix4x4 actual = MapColliders.EntityTransform(new Placed(Position, Rotation, SCALE), new Transform());

        Matrix4x4 expected = Matrix4x4.CreateScale(SCALE)
                             * Matrix4x4.CreateRotationZ(Radians(Rotation.Z))
                             * Matrix4x4.CreateRotationX(Radians(Rotation.X))
                             * Matrix4x4.CreateRotationY(Radians(Rotation.Y))
                             * Matrix4x4.CreateTranslation(Position);
        Vector3[] points = [new(0, 0, 0), new(100, 0, 0), new(0, 100, 0), new(0, 0, 100), new(-75, 40, 150)];
        foreach (Vector3 point in points) {
            Vector3 got = Vector3.Transform(point, actual);
            Vector3 want = Vector3.Transform(point, expected);
            Assert.That(Vector3.Distance(got, want), Is.LessThan(0.01f), $"{point}: {got} instead of {want}");
        }
    }

    [Test]
    public void GeneratedBoxTurnsAboutZOnlyAndIsNotScaled() {
        Matrix4x4 actual = MapColliders.GeneratedBoxTransform(new Placed(Position, Rotation, SCALE));

        Matrix4x4 expected = Matrix4x4.CreateRotationZ(Radians(Rotation.Z)) * Matrix4x4.CreateTranslation(Position);
        Vector3[] points = [new(0, 0, 0), new(75, 0, 0), new(0, 75, 0), new(0, 0, 150), new(-75, 75, 150)];
        foreach (Vector3 point in points) {
            Vector3 got = Vector3.Transform(point, actual);
            Vector3 want = Vector3.Transform(point, expected);
            Assert.That(Vector3.Distance(got, want), Is.LessThan(0.01f), $"{point}: {got} instead of {want}");
        }
        // the box top stays one box height above the position, whatever the X/Y rotation and the scale
        Assert.That(Vector3.Transform(new Vector3(0, 0, 150), actual).Z, Is.EqualTo(Position.Z + 150).Within(0.01f));
    }

    // The rays of groups 0 and 9 pass a box the client moves to another group (water, 7). Before, each was a wall (9).
    [TestCase((ushort) 0, (ushort) 9)]
    [TestCase((ushort) 9, (ushort) 9)]
    [TestCase((ushort) 7, (ushort) 7)]
    public void AGeneratedBoxTakesItsEntitysGroupWhenRaysPassIt(ushort own, ushort group) {
        IMS2TriggerMesh mesh = DispatchProxy.Create<IMS2TriggerMesh, Entity>();
        ((Entity) (object) mesh).Values = new Dictionary<string, object> {
            ["get_EntityId"] = "0123456789abcdef0123456789abcdef",
            ["get_GeneratePhysX"] = true,
            ["get_Scale"] = 1f,
            ["get_PropCollisionGroup"] = own,
        };
        FieldEntity? made = MapColliders.Create((IMapEntity) mesh, (IPlaceable) mesh, Matrix4x4.Identity, 0);
        Assert.That((made as FieldBoxColliderEntity)?.CollisionGroup, Is.EqualTo(group));
    }

    // A whitebox reaches half its ShapeDimensions each way from its middle (PhysXWhiteboxService), turned and scaled with
    // the entity. Before, the bounds reached the whole width and depth each way.
    [Test]
    public void AWhiteboxesBoundsAreItsOwnSize() {
        IPhysXWhitebox whitebox = Whitebox(new Vector3(300, 150, 600), new Vector3(100, 60, 150));
        var placed = (IPlaceable) whitebox;
        var made = (FieldBoxColliderEntity) MapColliders.Create((IMapEntity) whitebox, placed, MapColliders.EntityTransform(placed, new Transform()), 0)!;
        Assert.That(made.Size, Is.EqualTo(new Vector3(100, 60, 150)));
        Assert.That(Vector3.Distance(made.Bounds.Min, new Vector3(250, 120, 525)), Is.LessThan(0.01f), $"{made.Bounds.Min}");
        Assert.That(Vector3.Distance(made.Bounds.Max, new Vector3(350, 180, 675)), Is.LessThan(0.01f), $"{made.Bounds.Max}");
    }

    // An invisible wall of one cell on a floor cube: no monster is put into that cell. With the bounds twice as wide the
    // wall fitted no cell and its cell stayed a place to spawn.
    [Test]
    public void NoSpawnTileStandsInAWhiteboxOfItsCell() {
        IMapEntity[] entities = [Floor(new Vector3(0, 0, 0)), Floor(new Vector3(150, 0, 0)), (IMapEntity) Whitebox(new Vector3(0, 0, 225), new Vector3(150, 150, 150))];
        List<FieldSpawnTile> tiles = MapDataMapper.Colliders(entities).QuerySpawnsList(new Vector3(0, 0, 150), 1000);
        Assert.That(tiles.Select(tile => tile.Position).Distinct(), Is.EqualTo(new[] { new Vector3(150, 0, 150) }));
    }

    private static List<Vector3> SpawnTiles(params IMapEntity[] entities) =>
        MapDataMapper.Colliders(entities).QuerySpawnsList(new Vector3(1500, 0, 150), 3000).Select(tile => tile.Position).Distinct()
            .OrderBy(at => at.X).ToList();

    // A wall that is not a whole cell (two and a half cells wide, off the grid) stands in the cells its shape fills. Its
    // bounds were divided by the block size twice, so it took the cells next to the map's origin instead and its own
    // stayed places to spawn.
    [Test]
    public void AWallOffTheGridTakesItsOwnCellsAndNoOthers() {
        List<IMapEntity> entities = Enumerable.Range(0, 20).Select(x => Floor(new Vector3(150 * x, 0, 0))).ToList();
        entities.Add((IMapEntity) Whitebox(new Vector3(1487.5f, 0, 300), new Vector3(375, 150, 300))); // x 1300 to 1675
        Assert.That(SpawnTiles([.. entities]).Select(at => (int) at.X / 150), Is.EqualTo(Enumerable.Range(0, 20).Except([9, 10, 11])));
    }

    // What leaves room for a body takes no tile: a wall over the head, a plate on the floor lower than a step.
    [Test]
    public void AWallOverTheHeadOrAStepTakesNoTile() {
        Assert.That(SpawnTiles(Floor(new Vector3(0, 0, 0)), Floor(new Vector3(150, 0, 0)),
            (IMapEntity) Whitebox(new Vector3(0, 0, 350), new Vector3(140, 140, 100)),
            (IMapEntity) Whitebox(new Vector3(190, 0, 175), new Vector3(140, 140, 50))), Has.Count.EqualTo(2));
    }

    // A cube with a second entity in its cell is a floor in either order; the last of the two decided it.
    [TestCase(false)]
    [TestCase(true)]
    public void ACubeSharingItsCellIsAFloorInEitherOrder(bool wallFirst) {
        IMapEntity floor = Floor(new Vector3(0, 0, 0)), wall = (IMapEntity) Whitebox(new Vector3(0, 0, 75), new Vector3(150, 150, 150));
        Assert.That(SpawnTiles(wallFirst ? [wall, floor] : [floor, wall]), Is.EqualTo(new[] { new Vector3(0, 0, 150) }));
    }

    private static IPhysXWhitebox Whitebox(Vector3 position, Vector3 size) {
        IPhysXWhitebox whitebox = DispatchProxy.Create<IPhysXWhitebox, Entity>();
        ((Entity) (object) whitebox).Values = new Dictionary<string, object> {
            ["get_EntityId"] = "0123456789abcdef0123456789abcdef",
            ["get_Position"] = position,
            ["get_Scale"] = 1f,
            ["get_ShapeDimensions"] = size,
        };
        return whitebox;
    }

    private static IMapEntity Floor(Vector3 position) {
        IMS2TriggerMesh mesh = DispatchProxy.Create<IMS2TriggerMesh, Entity>();
        ((Entity) (object) mesh).Values = new Dictionary<string, object> {
            ["get_EntityId"] = "0123456789abcdef0123456789abcdef",
            ["get_GeneratePhysX"] = true,
            ["get_Position"] = position,
            ["get_Scale"] = 1f,
        };
        return (IMapEntity) mesh;
    }

    // A map entity with these properties and the default of each other one.
    public class Entity : DispatchProxy {
        public Dictionary<string, object> Values = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            Values.TryGetValue(method!.Name, out object? value) ? value
            : method.ReturnType == typeof(string) ? string.Empty
            : method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
    }

    private sealed class Placed(Vector3 position, Vector3 rotation, float scale) : IPlaceable {
        public Vector3 Position { get; } = position;
        public Vector3 Rotation { get; } = rotation;
        public float Scale { get; } = scale;
    }
}
