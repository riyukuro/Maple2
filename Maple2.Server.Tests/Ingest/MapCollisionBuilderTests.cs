using System;
using System.Collections.Generic;
using System.Numerics;
using Maple2.File.Ingest.Helpers;
using Maple2.Model.Game.Field;
using Maple2.Tools.VectorMath;

namespace Maple2.Server.Tests.Ingest;

// How the ingest sorts a map's colliders into the world collision (MapCollisionBuilder): boxes on the 150 grid become
// solid cells, other boxes and floor-only boxes go in the tree, and a mesh cooked from a box becomes a box.
public class MapCollisionBuilderTests {
    private static readonly Vector3 CellMin = new(-75, -75, 0);
    private static readonly Vector3 CellMax = new(75, 75, 150);

    private static (FieldCollision Collision, MapCollisionBuilder.Census Census) Build(Action<MapCollisionBuilder> add) {
        var census = new MapCollisionBuilder.Census();
        var builder = new MapCollisionBuilder(census);
        add(builder);
        return (builder.ToCollision(), census);
    }

    // One block at a negative cell (x -150, y -300, z 600 to 750) fills that grid cell and nothing else.
    [Test]
    public void AGridBoxAtNegativeCoordinates_FillsItsCell() {
        (FieldCollision collision, MapCollisionBuilder.Census census) = Build(builder =>
            builder.AddBox("whitebox", "tok", false, Vector3.Zero, Matrix4x4.CreateTranslation(-150, -300, 600), CellMin, CellMax));

        Assert.Multiple(() => {
            Assert.That(census.Counts.GetValueOrDefault("grid-cell"), Is.EqualTo(1));
            Assert.That(collision.BoxCount, Is.Zero);
            Assert.That(collision.ColumnCount, Is.EqualTo(1));
            Assert.That(collision.GroundAt(-150, -300, 800, 75, 200), Is.EqualTo(750));
            Assert.That(collision.Inside(new Vector3(-150, -300, 675)), Is.True);
            Assert.That(collision.GroundAt(0, -300, 800, 75, 200), Is.Null, "the next cell east");
            Assert.That(collision.GroundAt(-150, -150, 800, 75, 200), Is.Null, "the next cell north");
        });
    }

    // A box two cells wide, three deep and two high on the grid fills all twelve cells.
    [Test]
    public void AGridBoxOverSeveralCells_FillsEachOfThem() {
        (FieldCollision collision, MapCollisionBuilder.Census census) = Build(builder =>
            builder.AddBox("whitebox", "tok", false, Vector3.Zero, Matrix4x4.Identity, CellMin, new Vector3(225, 375, 300)));

        Assert.Multiple(() => {
            Assert.That(census.Counts.GetValueOrDefault("grid-multi"), Is.EqualTo(1));
            Assert.That(collision.BoxCount, Is.Zero);
            Assert.That(collision.ColumnCount, Is.EqualTo(6));
            foreach ((float x, float y) in new[] { (0f, 0f), (150f, 0f), (0f, 300f), (150f, 300f) }) {
                Assert.That(collision.GroundAt(x, y, 400, 150, 200), Is.EqualTo(300), $"top at {x}, {y}");
                Assert.That(collision.Inside(new Vector3(x, y, 150)), Is.True, $"inside at {x}, {y}");
            }
            Assert.That(collision.GroundAt(300, 0, 400, 150, 500), Is.Null, "past its east face");
        });
    }

    // A grid box that is a floor only goes in the tree as a floor-only box: it holds up what stands on it but is no
    // inside and no wall.
    [Test]
    public void AFloorOnlyGridBox_GoesInTheTreeAsAFloor() {
        (FieldCollision collision, _) = Build(builder =>
            builder.AddBox("whitebox", "tok|disabled", true, Vector3.Zero, Matrix4x4.Identity, CellMin, CellMax));

        Assert.Multiple(() => {
            Assert.That(collision.SpanCount, Is.Zero);
            Assert.That(collision.FloorOnlyBoxCount, Is.EqualTo(1));
            Assert.That(collision.GroundAt(0, 0, 200, 75, 200), Is.EqualTo(150));
            Assert.That(collision.Inside(new Vector3(0, 0, 75)), Is.False);
            Assert.That(collision.Blocked(new Vector3(-300, 0, 0), new Vector3(300, 0, 0), 1, 140, 10, out _), Is.False);
        });
    }

    // A box moved off the grid, and one turned 30 degrees, go in the tree as solid boxes; the turned one keeps its
    // turn (a point in the corner of its bounds is not on it).
    [Test]
    public void OffGridAndTurnedBoxes_GoInTheTree() {
        (FieldCollision moved, _) = Build(builder =>
            builder.AddBox("whitebox", "tok", false, Vector3.Zero, Matrix4x4.CreateTranslation(10, 0, 0), CellMin, CellMax));
        (FieldCollision turned, MapCollisionBuilder.Census census) = Build(builder =>
            builder.AddBox("whitebox", "tok", false, new Vector3(0, 0, 30), Matrix4x4.CreateRotationZ(MathF.PI / 6), CellMin, CellMax));

        Assert.Multiple(() => {
            Assert.That(moved.SpanCount, Is.Zero);
            Assert.That(moved.BoxCount, Is.EqualTo(1));
            Assert.That(moved.GroundAt(80, 0, 200, 75, 200), Is.EqualTo(150));
            Assert.That(turned.SpanCount, Is.Zero);
            Assert.That(turned.BoxCount, Is.EqualTo(1));
            Assert.That(census.Counts.GetValueOrDefault("box-turned"), Is.EqualTo(1));
            Assert.That(turned.GroundAt(0, 0, 200, 75, 200), Is.EqualTo(150).Within(0.01f));
            // (100, 0) is inside the turned box's bounds (half width 102.5) but 12 past its face.
            Assert.That(turned.GroundAt(100, 0, 200, 75, 200), Is.Null);
        });
    }

    // Two triangles per face, the top face wound up.
    private static Vector3[] Cuboid(Vector3 min, Vector3 max, bool top = true) {
        Vector3 Corner(int x, int y, int z) => new(x == 0 ? min.X : max.X, y == 0 ? min.Y : max.Y, z == 0 ? min.Z : max.Z);
        var faces = new List<Vector3[]> {
            new[] { Corner(0, 0, 0), Corner(0, 1, 0), Corner(1, 1, 0), Corner(1, 0, 0) },
            new[] { Corner(0, 0, 0), Corner(1, 0, 0), Corner(1, 0, 1), Corner(0, 0, 1) },
            new[] { Corner(1, 0, 0), Corner(1, 1, 0), Corner(1, 1, 1), Corner(1, 0, 1) },
            new[] { Corner(1, 1, 0), Corner(0, 1, 0), Corner(0, 1, 1), Corner(1, 1, 1) },
            new[] { Corner(0, 1, 0), Corner(0, 0, 0), Corner(0, 0, 1), Corner(0, 1, 1) },
        };
        if (top) {
            faces.Add(new[] { Corner(0, 0, 1), Corner(1, 0, 1), Corner(1, 1, 1), Corner(0, 1, 1) });
        }
        var triangles = new List<Vector3>();
        foreach (Vector3[] q in faces) {
            triangles.AddRange([q[0], q[1], q[2], q[0], q[2], q[3]]);
        }
        return triangles.ToArray();
    }

    // A mesh whose triangles all lie on its bounds' faces with a whole top is a box; an open-topped one, or a wedge
    // with a slope across its bounds, is not.
    [Test]
    public void AMeshCookedFromABox_IsBoxShaped() {
        var min = new Vector3(0, 0, 0);
        var max = new Vector3(100, 60, 40);
        var bounds = new BoundingBox3(min, max);
        Vector3[] wedge = [
            new(0, 0, 0), new(100, 0, 0), new(100, 60, 40),
            new(0, 0, 0), new(100, 60, 40), new(0, 60, 40),
        ];

        Assert.Multiple(() => {
            Assert.That(MapCollisionBuilder.BoxShaped(Cuboid(min, max), bounds), Is.True, "box");
            Assert.That(MapCollisionBuilder.BoxShaped(Cuboid(min, max, top: false), bounds), Is.False, "open top");
            Assert.That(MapCollisionBuilder.BoxShaped(wedge, bounds), Is.False, "wedge");
        });
    }

    // Of a mesh's triangles the up-facing floor and the upright wall are kept and the down-facing one is left out; a
    // floor-only mesh keeps only the floor.
    [Test]
    public void AMesh_KeepsFloorsAndWalls() {
        Vector3[] model = [
            new(0, 0, 100), new(100, 0, 100), new(100, 100, 100),
            new(0, 0, 0), new(0, 100, 0), new(0, 100, 100),
            new(0, 0, 50), new(100, 100, 50), new(100, 0, 50),
        ];
        (FieldCollision solid, _) = Build(builder => builder.AddMesh("tok", false, 1, model, Matrix4x4.Identity));
        (FieldCollision floor, _) = Build(builder => builder.AddMesh("tok|disabled", true, 1, model, Matrix4x4.Identity));

        Assert.Multiple(() => {
            Assert.That(solid.TriangleCount, Is.EqualTo(2));
            Assert.That(floor.TriangleCount, Is.EqualTo(1));
            Assert.That(floor.GroundAt(80, 20, 150, 75, 200), Is.EqualTo(100).Within(0.01f));
        });
    }
}
