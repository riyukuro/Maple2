using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Maple2.Model.Common;
using Maple2.Model.Metadata.FieldEntity;
using Maple2.Tools.VectorMath;
using Maple2.Model.Game.Field;
using Maple2.PacketLib.Tools;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Tests.Metadata;

// The map-data blob starts with a marker and a format version; a blob of another layout stops with "Rerun Ingest!".
public class MapDataFormatTests {
    private static byte[] Blob() {
        var writer = new ByteWriter();
        writer.WriteClass(new FieldAccelerationStructure());
        return writer.ToArray();
    }

    [Test]
    public void CurrentFormatReads() {
        byte[] blob = Blob();
        var reader = new ByteReader(blob, 0);
        Assert.Multiple(() => {
            Assert.That(BitConverter.ToInt32(blob, 0), Is.EqualTo(FieldAccelerationStructure.FormatMarker));
            Assert.That(BitConverter.ToInt32(blob, 4), Is.EqualTo(FieldAccelerationStructure.FormatVersion));
            Assert.DoesNotThrow(() => reader.ReadClassWithNew<FieldAccelerationStructure>());
            Assert.That(reader.Position, Is.EqualTo(blob.Length));
        });
    }

    // A vibrate object keeps its materialTag (the vibrate_object condition code) and ShapeDimensions (its hit box)
    // through the map data.
    [Test]
    public void VibrateMaterialReads() {
        var tree = new FieldVibrateEntity(new FieldEntityId(1, 2, "tree"), Vector3.Zero, Vector3.Zero, 1,
            new BoundingBox3(), BreakDefense: 99, BreakTick: 0, VibrateIndex: 0, MaterialTag: "wood",
            ShapeDimensions: new Vector3(150, 300, 450), ResetTimer: 99999000);
        var structure = new FieldAccelerationStructure();
        structure.AddEntities(new Dictionary<Vector3S, List<FieldEntity>>(), new Vector3S(short.MaxValue, 0, 0),
            new Vector3S(0, 0, 0), [tree], 1);
        var writer = new ByteWriter();
        writer.WriteClass(structure);

        var read = new ByteReader(writer.ToArray(), 0).ReadClassWithNew<FieldAccelerationStructure>();
        Assert.Multiple(() => {
            Assert.That(read.GetVibrateEntity("tree")?.MaterialTag, Is.EqualTo("wood"));
            Assert.That(read.GetVibrateEntity("tree")?.ShapeDimensions, Is.EqualTo(new Vector3(150, 300, 450)), "the client's hit box");
            Assert.That(read.GetVibrateEntity("tree")?.ResetTimer, Is.EqualTo(99999000), "how long it stays broken");
        });
    }

    // A version 6 blob (the last ingest's: no ResetTimer) still reads, its vibrate objects with no reset timer, so
    // the server runs on that data DB until the next ingest.
    [Test]
    public void Version6VibrateReadsWithNoResetTimer() {
        const int mark = 0x5A5A5A7A;
        var tree = new FieldVibrateEntity(new FieldEntityId(1, 2, "tree"), Vector3.Zero, Vector3.Zero, 1,
            new BoundingBox3(), BreakDefense: 99, BreakTick: 6000, VibrateIndex: 0, MaterialTag: "wood",
            ShapeDimensions: new Vector3(150, 300, 450), ResetTimer: mark);
        var structure = new FieldAccelerationStructure();
        structure.AddEntities(new Dictionary<Vector3S, List<FieldEntity>>(), new Vector3S(short.MaxValue, 0, 0),
            new Vector3S(0, 0, 0), [tree], 1);
        var writer = new ByteWriter();
        writer.WriteClass(structure);
        List<byte> blob = writer.ToArray().ToList();
        int at = blob.ToArray().AsSpan().IndexOf(BitConverter.GetBytes(mark));
        Assert.That(at, Is.GreaterThan(8));
        blob.RemoveRange(at, 4);
        byte[] old = blob.ToArray();
        BitConverter.GetBytes(6).CopyTo(old, 4);

        var reader = new ByteReader(old, 0);
        var read = reader.ReadClassWithNew<FieldAccelerationStructure>();
        Assert.Multiple(() => {
            Assert.That(read.GetVibrateEntity("tree")?.ResetTimer, Is.EqualTo(0));
            Assert.That(read.GetVibrateEntity("tree")?.ShapeDimensions, Is.EqualTo(new Vector3(150, 300, 450)));
            Assert.That(reader.Position, Is.EqualTo(old.Length));
        });
    }

    [Test]
    public void Version5Stops() {
        byte[] blob = Blob();
        BitConverter.GetBytes(5).CopyTo(blob, 4);
        Assert.Throws<InvalidOperationException>(() => FieldAccelerationStructure.ReadFormat(new ByteReader(blob, 0)));
    }

    // A box collider keeps the client's PhysX group through the map data: the line of sight tests only groups 0 and 9.
    [Test]
    public void BoxColliderGroupReads() {
        var whitebox = new FieldBoxColliderEntity(new FieldEntityId(3, 4, "wall"), new Vector3(0, 0, 0), Vector3.Zero, 1,
            new BoundingBox3(new Vector3(-50, -50, 0), new Vector3(50, 50, 300)), new Vector3(100, 100, 300), IsWhiteBox: true,
            IsFluid: false, MapAttribute: default, CollisionGroup: 7);
        var structure = new FieldAccelerationStructure();
        structure.AddEntities(new Dictionary<Vector3S, List<FieldEntity>>(), new Vector3S(short.MaxValue, 0, 0),
            new Vector3S(0, 0, 0), [whitebox], 0);
        var writer = new ByteWriter();
        writer.WriteClass(structure);

        var read = new ByteReader(writer.ToArray(), 0).ReadClassWithNew<FieldAccelerationStructure>();
        var groups = new List<ushort>();
        read.QueryBox(new Vector3(-100, -100, -100), new Vector3(100, 100, 400), entity => {
            if (entity is FieldBoxColliderEntity box) groups.Add(box.CollisionGroup);
        });
        Assert.That(groups, Is.EqualTo(new List<ushort> { 7 }));
    }

    // A blob from the older ingest starts with the grid size: it has no marker.
    [Test]
    public void UnmarkedBlobStops() {
        byte[] old = Blob().Skip(8).ToArray();
        var reader = new ByteReader(old, 0);
        var error = Assert.Throws<InvalidOperationException>(() => reader.ReadClassWithNew<FieldAccelerationStructure>());
        Assert.That(error!.Message, Does.Contain("Rerun Ingest!"));
    }

    [Test]
    public void OtherVersionStops() {
        byte[] blob = Blob();
        BitConverter.GetBytes(FieldAccelerationStructure.FormatVersion + 1).CopyTo(blob, 4);
        var error = Assert.Throws<InvalidOperationException>(() => FieldAccelerationStructure.ReadFormat(new ByteReader(blob, 0)));
        Assert.That(error!.Message, Does.Contain($"format {FieldAccelerationStructure.FormatVersion + 1}").And.Contain("Rerun Ingest!"));
    }

    // Read as the old layout's grid size (two shorts), the marker is negative in X and Y, which no map has.
    [Test]
    public void MarkerIsNoGridSize() {
        byte[] marker = BitConverter.GetBytes(FieldAccelerationStructure.FormatMarker);
        Assert.Multiple(() => {
            Assert.That(BitConverter.ToInt16(marker, 0), Is.Negative);
            Assert.That(BitConverter.ToInt16(marker, 2), Is.Negative);
        });
    }
}
