using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Maple2.Model.Game.Field;
using Maple2.PacketLib.Tools;

namespace Maple2.Server.Tests.Game;

// The map's world collision as stored in map data (FieldCollision.WriteTo / ReadFrom): what is written reads back the
// same, and a blob whose indices point outside its arrays is refused at load.
public class FieldCollisionTests {
    // A block floor (top 900) with a row of eight pillars and two floor triangles: ten shapes, so the tree has inner
    // nodes and more than one leaf.
    private static FieldCollision Sample() {
        List<(int, int, int)> cells = Floor();
        var boxes = new List<FieldCollision.Box>();
        for (int i = 0; i < 8; i++) {
            boxes.Add(Box(new Vector3(-500 + 120 * i, -20, 900), new Vector3(-460 + 120 * i, 20, 960 + 10 * i)));
        }
        FieldCollision.Triangle[] triangles = [
            new(new Vector3(-100, 300, 900), new Vector3(100, 300, 930), new Vector3(100, 500, 930)),
            new(new Vector3(-100, 300, 900), new Vector3(100, 500, 930), new Vector3(-100, 500, 900)),
        ];
        return new FieldCollision(cells, boxes, triangles, [Box(new Vector3(400, 400, 900), new Vector3(500, 500, 950))]);
    }

    // Block cells with their top at 900 over x and y from -675 to 675.
    private static List<(int, int, int)> Floor() {
        var cells = new List<(int, int, int)>();
        for (int x = -4; x <= 4; x++) {
            for (int y = -4; y <= 4; y++) {
                cells.Add((x, y, 5));
            }
        }
        return cells;
    }

    internal static FieldCollision.Box Box(Vector3 min, Vector3 max) {
        return new FieldCollision.Box(0.5f * (min + max), Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, 0.5f * (max - min));
    }

    private static byte[] Write(FieldCollision collision) {
        var writer = new ByteWriter();
        collision.WriteTo(writer);
        return writer.ToArray();
    }

    private static FieldCollision Read(byte[] blob) {
        var collision = new FieldCollision();
        collision.ReadFrom(new ByteReader(blob));
        return collision;
    }

    // Where each part of a blob starts (the first element after its count), with the counts, in WriteTo's order.
    private static Dictionary<string, int> Layout(byte[] blob) {
        var at = new Dictionary<string, int>();
        int offset = 16;
        foreach ((string name, int size) in new[] { ("columns", 4), ("spans", 2), ("boxes", 60), ("solid", 0), ("triangles", 36), ("refs", 4), ("nodes", 32) }) {
            if (size == 0) {
                at[name] = offset;
                offset += 4;
                continue;
            }
            int count = BitConverter.ToInt32(blob, offset);
            at[name] = offset + 4;
            at[name + "#"] = count;
            offset += 4 + count * size;
        }
        Assert.That(offset, Is.EqualTo(blob.Length), "layout");
        return at;
    }

    private static void Put(byte[] blob, int offset, int value) {
        BitConverter.GetBytes(value).CopyTo(blob, offset);
    }

    [Test]
    public void WrittenCollision_ReadsBackTheSame() {
        FieldCollision collision = Sample();
        byte[] blob = Write(collision);

        FieldCollision read = Read(blob);

        Assert.Multiple(() => {
            Assert.That(collision.NodeCount, Is.GreaterThan(1), "the tree has inner nodes");
            Assert.That(Write(read), Is.EqualTo(blob));
            Assert.That(read.Bytes, Is.EqualTo(collision.Bytes));
            Assert.That(read.FloorOnlyBoxCount, Is.EqualTo(1));
            for (int i = 0; i < 8; i++) {
                Assert.That(read.GroundAt(-480 + 120 * i, 0, 1000, 75, 200), Is.EqualTo(960 + 10 * i), $"pillar {i}");
            }
            Assert.That(read.GroundAt(100, 400, 1000, 75, 200), Is.EqualTo(930).Within(0.01f), "slope");
            Assert.That(read.GroundAt(450, 450, 1000, 75, 200), Is.EqualTo(950), "floor-only box");
            Assert.That(read.Inside(new Vector3(450, 450, 920)), Is.False, "floor-only box");
            Assert.That(read.Inside(new Vector3(0, 0, 850)), Is.True, "block");
        });
    }

    // Each blob below has one index past its array (or a node tree with a cycle). These loaded before and threw
    // IndexOutOfRangeException (or looped) in the first query that reached the bad index, in a field tick.
    [TestCase("grid size")]
    [TestCase("solid boxes")]
    [TestCase("column order")]
    [TestCase("ref past triangles")]
    [TestCase("ref past boxes")]
    [TestCase("leaf past refs")]
    [TestCase("child before parent")]
    [TestCase("child past nodes")]
    public void ABlobWithAnIndexOutOfRange_IsRefusedAtLoad(string bad) {
        FieldCollision collision = Sample();
        byte[] blob = Write(collision);
        Dictionary<string, int> at = Layout(blob);
        int nodes = at["nodes#"];
        int Node(int index, int field) => at["nodes"] + 32 * index + field;
        int leaf = Enumerable.Range(0, nodes).First(i => BitConverter.ToInt32(blob, Node(i, 28)) > 0);
        Assert.That(BitConverter.ToInt32(blob, Node(0, 28)), Is.Zero, "the root is an inner node");

        switch (bad) {
            case "grid size":
                Put(blob, 8, BitConverter.ToInt32(blob, 8) + 1);
                break;
            case "solid boxes":
                Put(blob, at["solid"], at["boxes#"] + 1);
                break;
            case "column order":
                Put(blob, at["columns"] + 4, int.MaxValue);
                break;
            case "ref past triangles":
                Put(blob, at["refs"], at["triangles#"]);
                break;
            case "ref past boxes":
                Put(blob, at["refs"], ~at["boxes#"]);
                break;
            case "leaf past refs":
                Put(blob, Node(leaf, 28), at["refs#"] + 1);
                break;
            case "child before parent":
                Put(blob, Node(0, 12), 0);
                break;
            case "child past nodes":
                Put(blob, Node(0, 12), nodes - 1);
                break;
        }

        Assert.Throws<InvalidDataException>(() => Read(blob));
    }

    // A box turned 45 degrees about z (half 100 by 100, z 900 to 1050, centred at x 450) over the block floor: a point
    // inside the turned square but past its unturned half width stands on it and is inside it, a point inside its
    // bounds but outside the square is not, and a body moving along x meets its corner, not its bounds.
    [Test]
    public void ATurnedBox_IsQueriedInItsOwnAxes() {
        float c = MathF.Sqrt(0.5f);
        var turned = new FieldCollision.Box(new Vector3(450, 0, 975), new Vector3(c, c, 0), new Vector3(-c, c, 0), Vector3.UnitZ, new Vector3(100, 100, 75));
        var collision = new FieldCollision(Floor(), [turned], []);

        bool hit = collision.Blocked(new Vector3(200, 0, 900), new Vector3(700, 0, 900), 1, 140, 70, out float fraction);
        bool beside = collision.Blocked(new Vector3(200, 150, 900), new Vector3(700, 150, 900), 1, 140, 70, out _);

        Assert.Multiple(() => {
            Assert.That(collision.GroundAt(570, 0, 1100, 75, 300), Is.EqualTo(1050).Within(0.01f), "inside the square");
            Assert.That(collision.GroundAt(550, 100, 1100, 75, 300), Is.EqualTo(900), "in its bounds, outside the square");
            Assert.That(collision.Inside(new Vector3(570, 0, 975)), Is.True);
            Assert.That(collision.Inside(new Vector3(550, 100, 975)), Is.False);
            Assert.That(hit, Is.True);
            // The corner (x 450 - 100 * sqrt 2), less the body's half width along the turned axes.
            Assert.That(200 + 500 * fraction, Is.EqualTo(450 - 101.41f * MathF.Sqrt(2)).Within(0.5f));
            Assert.That(beside, Is.False, "past the corner at y 150, inside the bounds");
        });
    }

    // A body moving along the row of pillars (more shapes than one leaf holds) is stopped by the first pillar it meets
    // from either end, and each pillar is a floor and an inside of its own.
    [Test]
    public void ARowOfPillars_TheBodyMeetsTheNearestFromEitherEnd() {
        FieldCollision collision = Sample();

        bool east = collision.Blocked(new Vector3(-600, 0, 901), new Vector3(600, 0, 901), 1, 140, 10, out float fromWest);
        bool west = collision.Blocked(new Vector3(600, 0, 901), new Vector3(-600, 0, 901), 1, 140, 10, out float fromEast);

        Assert.Multiple(() => {
            Assert.That(collision.NodeCount, Is.GreaterThanOrEqualTo(3));
            Assert.That(east && west, Is.True);
            Assert.That(-600 + 1200 * fromWest, Is.EqualTo(-501).Within(0.01f), "first pillar's west face");
            Assert.That(600 - 1200 * fromEast, Is.EqualTo(381).Within(0.01f), "last pillar's east face");
            for (int i = 0; i < 8; i++) {
                Assert.That(collision.GroundAt(-480 + 120 * i, 0, 1000, 75, 200), Is.EqualTo(960 + 10 * i), $"pillar {i}");
                Assert.That(collision.Inside(new Vector3(-480 + 120 * i, 0, 930)), Is.True, $"pillar {i}");
                Assert.That(collision.Inside(new Vector3(-420 + 120 * i, 0, 930)), Is.False, $"between pillars {i}");
            }
        });
    }

    // The empty collision a map without colliders gets reads back.
    [Test]
    public void EmptyCollision_ReadsBack() {
        var empty = new FieldCollision([], [], []);

        FieldCollision read = Read(Write(empty));

        Assert.Multiple(() => {
            Assert.That(read.IsEmpty, Is.True);
            Assert.That(read.GroundAt(0, 0, 900, 75, 1500), Is.Null);
        });
    }

    // A design lab room's collision: its map's (cells, boxes, triangles) with the room's cubes added as cells.
    [Test]
    public void WithCellsKeepsTheMapAndAddsTheCubes() {
        FieldCollision map = Sample();
        FieldCollision room = map.WithCells([(-2, 2, 6), (-2, 2, 7)]);
        Assert.Multiple(() => {
            Assert.That(room.GroundAt(-300, 300, 1300, 75, 1500), Is.EqualTo(1200).Within(0.01f), "the cubes stand on the floor");
            Assert.That(room.GroundAt(300, 300, 1000, 75, 1500), Is.EqualTo(900).Within(0.01f), "the map's own cells stay");
            Assert.That(room.SolidBoxes().Count(), Is.EqualTo(map.SolidBoxes().Count()));
            Assert.That(room.Triangles, Is.SameAs(map.Triangles));
            Assert.That(map.GroundAt(-300, 300, 1300, 75, 1500), Is.EqualTo(900).Within(0.01f), "the map is not changed");
        });
    }

    // Four 180-degree-rotated 150x150 floor slabs meeting at their exact shared corner seam (4425, 4425) — Chaos
    // Balrog's 2700 platform on 02000419_bf, where sin(pi) = -8.74e-8 pushed the local dot product to 75.0000065
    // against half = 75 and slipped through every slab.
    [Test]
    public void RotatedBoxSeam_FloorQueryHitsTheSharedCorner() {
        var rot = Matrix4x4.CreateRotationZ(MathF.PI);
        var axisX = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitX, rot));
        var axisY = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitY, rot));
        var axisZ = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, rot));
        var half = new Vector3(75f, 75f, (2700f - 2663.868f) * 0.5f);
        float centerZ = 2700f - half.Z;
        FieldCollision.Box[] slabs = [
            new(new Vector3(4350, 4350, centerZ), axisX, axisY, axisZ, half),
            new(new Vector3(4500, 4350, centerZ), axisX, axisY, axisZ, half),
            new(new Vector3(4350, 4500, centerZ), axisX, axisY, axisZ, half),
            new(new Vector3(4500, 4500, centerZ), axisX, axisY, axisZ, half),
        ];
        var subFloor = new List<(int, int, int)>();
        for (int cx = 28; cx <= 31; cx++) {
            for (int cy = 28; cy <= 31; cy++) {
                subFloor.Add((cx, cy, 16)); // top 2550
            }
        }
        var collision = new FieldCollision(subFloor, slabs, []);

        Assert.Multiple(() => {
            Assert.That(collision.GroundAt(4425, 4425, 2750, 75, 150), Is.EqualTo(2700).Within(0.01f), "shared 4-slab corner");
            Assert.That(collision.GroundAt(4425, 4425, 2750, 75, 500), Is.EqualTo(2700).Within(0.01f), "hits slab, not sub-floor");
            Assert.That(collision.GroundAt(4270, 4425, 2750, 75, 150), Is.Null, "past west edge of slabs");
            Assert.That(collision.GroundAt(4270, 4425, 2750, 75, 500), Is.EqualTo(2550), "sub-floor past west edge");
        });
    }
}
