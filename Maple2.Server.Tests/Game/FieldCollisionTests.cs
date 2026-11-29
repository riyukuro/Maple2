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
        var cells = new List<(int, int, int)>();
        for (int x = -4; x <= 4; x++) {
            for (int y = -4; y <= 4; y++) {
                cells.Add((x, y, 5));
            }
        }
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
}
