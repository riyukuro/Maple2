using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using Maple2.File.Flat;
using Maple2.File.Flat.maplestory2library;
using Maple2.File.Flat.standardmodellibrary;
using Maple2.File.Ingest.Helpers;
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
