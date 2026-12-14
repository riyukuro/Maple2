using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Slot = Maple2.File.Parser.Xml.Item.Slot;

namespace Maple2.Server.Tests.Game;

// A new cap starts at its model's values (CCapExtraData::vfunc_4 @0x14059b580, commonfiles/itemextradata.cpp:735-761):
// of the first slot's first asset, a random <custom> gives the first two vectors and a random <userrotation> point the
// fourth, and a random value of the slot's first <scale> the last float, 1 when that has none. That float is the weight
// the cap's "Editable Mesh" morph is drawn at (equipment.cpp:2829-2834). The server made every cap with all of them at
// 0: a cap the server gave drew its morph at weight 0 and kept its default rotation. A stored row whose last float is 0
// loads with the model's values.
public class ItemCapDefaultTests {
    private const int Cap = 11300002;

    private static ItemMetadata Metadata(ItemMetadataCap? cap) =>
        TestGameSession.Metadata(Cap, EquipSlot.CP) with { Cap = cap };

    // The <userrotation> rows of item 11300002's model (KR item model data), as the ingest reads them.
    private static readonly Vector3[] StylishCapPoints = ItemMapper.CapPoints([
        Rotation("x", 10, 10, 5, 5, 5, 5),
        Rotation("y", 0, 0, -15, 15, -15, 15),
        Rotation("z", 0, 180, -100, -100, 100, -100),
    ]);

    private static Slot.UserRotation Rotation(string axis, params float[] values) => new() { axis = axis, @default = values };

    [Test]
    public void UserRotationRows_GiveOnePointPerDefault() {
        Assert.That(StylishCapPoints, Is.EqualTo(new[] {
            new Vector3(10, 0, 0), new Vector3(10, 0, 180), new Vector3(5, -15, -100),
            new Vector3(5, 15, -100), new Vector3(5, -15, 100), new Vector3(5, 15, -100),
        }));
    }

    // Each row resizes the list to its own count: entries it keeps keep their values, new ones start at 0, and a row
    // of another axis is skipped (itemdatastruct.cpp:332-360).
    [Test]
    public void UserRotationRows_ResizeTheList() {
        Vector3[] points = ItemMapper.CapPoints([
            Rotation("x", 1, 2, 3),
            Rotation("w", 9, 9, 9, 9),
            Rotation("Y", 4),
            Rotation("z", 5, 6),
        ]);

        Assert.That(points, Is.EqualTo(new[] { new Vector3(1, 4, 5), new Vector3(0, 0, 6) }));
    }

    [Test]
    public void ANewCapWithoutAScale_DrawsItsMorphAtWeight1() {
        var item = new Item(Metadata(new ItemMetadataCap([], StylishCapPoints, [])));

        var cap = (CapAppearance) item.Appearance!;
        Assert.That(cap.Unknown, Is.EqualTo(1f), "morph weight");
        Assert.That(StylishCapPoints, Does.Contain(cap.Position4), "rotation of one point");
        Assert.That((cap.Position1, cap.Position2, cap.Position3), Is.EqualTo((Vector3.Zero, Vector3.Zero, Vector3.Zero)));
    }

    // Every custom, point and scale value can be picked, the custom's position and rotation together.
    [Test]
    public void EveryCustomPointAndScale_CanBePicked() {
        var customs = new[] {
            new CapCustomMetadata(new Vector3(1, 2, 3), new Vector3(4, 5, 6)),
            new CapCustomMetadata(new Vector3(7, 8, 9), new Vector3(10, 11, 12)),
        };
        float[] scales = [0.2f, 0.4f, 0.6f, 0.8f, 1f, 1.3f];
        ItemMetadata metadata = Metadata(new ItemMetadataCap(customs, StylishCapPoints, scales));
        var random = new System.Random(5);
        var seenCustoms = new HashSet<(Vector3, Vector3)>();
        var seenPoints = new HashSet<Vector3>();
        var seenScales = new HashSet<float>();
        for (int i = 0; i < 400; i++) {
            CapAppearance cap = Item.CapDefault(metadata, EquipColor.None, random);
            seenCustoms.Add((cap.Position1, cap.Position2));
            seenPoints.Add(cap.Position4);
            seenScales.Add(cap.Unknown);
            Assert.That(cap.Position3, Is.EqualTo(Vector3.Zero));
        }

        Assert.That(seenCustoms, Is.EquivalentTo(customs.Select(custom => (custom.Position, custom.Rotation))));
        Assert.That(seenPoints, Is.EquivalentTo(StylishCapPoints.Distinct()));
        Assert.That(seenScales, Is.EquivalentTo(scales));
    }

    [Test]
    public void ACapWithoutModelValues_KeepsItsFloatsAtZero() {
        var cap = (CapAppearance) new Item(Metadata(null)).Appearance!;

        Assert.That(cap.Unknown, Is.EqualTo(0f));
        Assert.That(cap.Position4, Is.EqualTo(Vector3.Zero));
    }

    [Test]
    public void AStoredServerMadeCap_LoadsWithItsModelsValuesAndColor() {
        ItemMetadata metadata = Metadata(new ItemMetadataCap([], StylishCapPoints, [0.5f]));
        var color = new EquipColor(new Color(1, 2, 3, 4), new Color(5, 6, 7, 8), new Color(9, 10, 11, 12), 3, 2);

        var loaded = (CapAppearance) Item.LoadedAppearance(new CapAppearance(color), metadata);

        Assert.That(loaded.Unknown, Is.EqualTo(0.5f));
        Assert.That(StylishCapPoints, Does.Contain(loaded.Position4));
        Assert.That(loaded.Color, Is.EqualTo(color));
    }

    // A cap the player placed in the beauty shop before the fix: the client sent back the vectors it moved and the 0
    // it had been given. The vectors stay, the weight is the model's.
    [Test]
    public void AStoredPlacedCapWithWeightZero_KeepsItsPlacement() {
        ItemMetadata metadata = Metadata(new ItemMetadataCap([], StylishCapPoints, []));
        var stored = new CapAppearance(EquipColor.None, new Vector3(1, 2, 3), new Vector3(4, 5, 6), default, new Vector3(0, 0, 45));

        var loaded = (CapAppearance) Item.LoadedAppearance(stored, metadata);

        Assert.That((loaded.Position1, loaded.Position2, loaded.Position4),
            Is.EqualTo((new Vector3(1, 2, 3), new Vector3(4, 5, 6), new Vector3(0, 0, 45))));
        Assert.That(loaded.Unknown, Is.EqualTo(1f));
    }

    [Test]
    public void AStoredCapWithAWeight_LoadsAsStored() {
        ItemMetadata metadata = Metadata(new ItemMetadataCap([], StylishCapPoints, []));
        var stored = new CapAppearance(EquipColor.None, unknown: 0.7f);

        Assert.That(Item.LoadedAppearance(stored, metadata), Is.SameAs(stored));
    }

    // A model whose scale list holds 0 can give a weight of 0 itself: such a row is the model's and loads as stored.
    [Test]
    public void AStoredZeroWeight_ItsModelCanGive_LoadsAsStored() {
        ItemMetadata metadata = Metadata(new ItemMetadataCap([], StylishCapPoints, [0f, 1f]));
        var stored = new CapAppearance(EquipColor.None);

        Assert.That(Item.LoadedAppearance(stored, metadata), Is.SameAs(stored));
    }

    // A cap row stored with the plain appearance loads as a cap with the model's values, not with a weight of 0.
    [Test]
    public void ACapRowWithAPlainAppearance_LoadsWithItsModelsValues() {
        ItemMetadata metadata = Metadata(new ItemMetadataCap([], StylishCapPoints, [0.5f]));

        var loaded = (CapAppearance) Item.LoadedAppearance(new ItemAppearance(EquipColor.None), metadata);

        Assert.That(loaded.Unknown, Is.EqualTo(0.5f));
    }
}
