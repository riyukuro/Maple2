using System;
using System.Collections.Generic;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Game;

// A new makeup item starts its decal at its model's values (CDecalExtraData::vfunc_4 @0x14059a480,
// commonfiles/itemextradata.cpp:471-494): x, y and angle from a random <custom> of the decal (its rotation's z is the
// angle), the scale from a random value of the first slot's first <scale>, 1 when that has none. The server made it with
// all four floats at 0, and the client draws no decal of scale 0 (equipment.cpp:1745): a makeup item the server gave
// (a reward, a GM item) showed nothing when worn. A stored row with all four at 0 loads with the new values.
public class ItemDecalDefaultTests {
    private const int Makeup = 10400002;

    private static ItemMetadata Metadata(ItemMetadataDecal? decal) =>
        TestGameSession.Metadata(Makeup, EquipSlot.FD) with { Decal = decal };

    // The model of item 10400002 (KR item model data): two <custom> rows, scale value 0.1.
    private static readonly ItemMetadataDecal TwoCustoms = new([
        new DecalCustomMetadata(0.182373f, 0.083496f, -0.15f),
        new DecalCustomMetadata(0.330566f, 0.078613f, 0.15f),
    ], [0.1f]);

    [Test]
    public void ANewMakeupItem_TakesItsModelsCustomAndScale() {
        var item = new Item(Metadata(TwoCustoms));

        var decal = (DecalAppearance) item.Appearance!;
        Assert.That(decal.Position3, Is.EqualTo(0.1f), "scale");
        Assert.That(new[] { (decal.Position1, decal.Position2, decal.Position4) }, Is.SubsetOf(new[] {
            (0.182373f, 0.083496f, -0.15f),
            (0.330566f, 0.078613f, 0.15f),
        }), "x, y and angle of one custom");
    }

    // Every custom and every scale value can be picked, each with its own x, y and angle.
    [Test]
    public void TheDefault_PicksAmongTheCustomsAndScales() {
        var metadata = Metadata(TwoCustoms with { Scales = [0.5f, 0.75f] });
        var random = new Random(7);
        var seen = new HashSet<(float, float, float, float)>();
        for (int i = 0; i < 200; i++) {
            DecalAppearance decal = Item.DecalDefault(metadata, EquipColor.None, random);
            seen.Add((decal.Position1, decal.Position2, decal.Position3, decal.Position4));
        }
        Assert.That(seen, Is.EquivalentTo(new[] {
            (0.182373f, 0.083496f, 0.5f, -0.15f), (0.182373f, 0.083496f, 0.75f, -0.15f),
            (0.330566f, 0.078613f, 0.5f, 0.15f), (0.330566f, 0.078613f, 0.75f, 0.15f),
        }));
    }

    // No <custom>: x, y and angle stay 0; no scale value: the scale is 1. No decal block (no FD slot data): all 0.
    [Test]
    public void WithoutCustomsOrScales_TheBlocksDefaultsStay() {
        var bare = (DecalAppearance) new Item(Metadata(new ItemMetadataDecal([], []))).Appearance!;
        Assert.That((bare.Position1, bare.Position2, bare.Position3, bare.Position4), Is.EqualTo((0f, 0f, 1f, 0f)));

        var none = (DecalAppearance) new Item(Metadata(null)).Appearance!;
        Assert.That((none.Position1, none.Position2, none.Position3, none.Position4), Is.EqualTo((0f, 0f, 0f, 0f)));
    }

    // A stored makeup row with all four floats at 0 loads with a new decal's values and keeps its color; a row the
    // beauty shop wrote keeps its own values.
    [Test]
    public void AStoredZeroDecal_LoadsWithTheModelsValues() {
        ItemMetadata metadata = Metadata(TwoCustoms);
        var color = new EquipColor(new Color(1, 2, 3, 4), new Color(5, 6, 7, 8), new Color(9, 10, 11, 12), 3, 2);
        var made = new Item(metadata) { Appearance = new DecalAppearance(color) };
        Maple2.Database.Model.Item row = made!;

        var loaded = (DecalAppearance) row.Convert(metadata)!.Appearance!;

        Assert.That(loaded.Position3, Is.EqualTo(0.1f));
        Assert.That(loaded.Position1, Is.AnyOf(0.182373f, 0.330566f));
        Assert.That(loaded.Color, Is.EqualTo(color));

        var set = new DecalAppearance(color, 0.2f, 0.1f, 0.15f, 0.3f);
        Assert.That(Item.LoadedAppearance(set, metadata), Is.SameAs(set));
    }
}
