using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Validators;

// What a client may send for a look (LookRules), against made up items and palettes.
public class LookRulesTests {
    private const int Own = 2, Other = 5;
    private const float RightAngle = 0.001f; // EE_RIGHT_ANGLE_EPSILON: this close to a right angle the third angle is taken as 0
    private static readonly Color A = new(1, 2, 3, 255), B = new(4, 5, 6, 255), C = new(7, 8, 9, 255), Eye = new(10, 11, 12, 255), Mixed = new(99, 98, 97, 255);

    private static readonly ColorPaletteTable Palettes = new(new Dictionary<int, IReadOnlyDictionary<int, ColorPaletteTable.Entry>> {
        [Own] = new Dictionary<int, ColorPaletteTable.Entry> { [0] = new(A, B, C, 0, 0), [1] = new(C, A, B, 0, 0) },
        [Other] = new Dictionary<int, ColorPaletteTable.Entry> { [0] = new(B, C, A, 0, 0) },
        [LookRules.TrophyPaletteId] = new Dictionary<int, ColorPaletteTable.Entry> {
            [7] = new(A, default, C, 1, 1) { EyePrimary = Eye, EyeTertiary = B },
        },
    }) { ClientRows = true };

    private static readonly FeatureTable Mix = new(new Dictionary<string, int> { [LookRules.FreeColorFeature] = 1 });
    private static readonly FeatureTable MixAndTrophies = new(new Dictionary<string, int> { [LookRules.FreeColorFeature] = 1, [LookRules.TrophyPaletteFeature] = 1 });
    private static readonly FeatureTable None = new(new Dictionary<string, int>());

    private static ItemMetadata Item(EquipSlot slot, ItemMetadataLook? look) =>
        TestGameSession.Metadata(10200001, slot) with { Customize = new ItemMetadataCustomize(Own, 0) { Look = look } };

    private static bool Color(EquipColor color, EquipColor? worn = null, bool free = true, FeatureTable? features = null, EquipSlot slot = EquipSlot.HR,
                              ColorPaletteTable? palettes = null) =>
        LookRules.IsColorOffered(color, worn, Item(slot, new ItemMetadataLook(Own, free)), palettes ?? Palettes, features ?? Mix);

    [Test]
    public void AColorOfTheItemsPalette_IsItsRow() {
        Assert.Multiple(() => {
            Assert.That(Color(new EquipColor(A, B, C, Own, 0)), Is.True);
            Assert.That(Color(EquipColor.None), Is.True, "no color");
            Assert.That(Color(default), Is.True, "no color, sent as a zeroed record");
            Assert.That(Color(new EquipColor(A, default, default, 0, 0)), Is.False, "a color of no palette with a row");
            Assert.That(Color(new EquipColor(A, B, C, Own, 1)), Is.False, "another row's values");
            Assert.That(Color(new EquipColor(Mixed, B, C, Own, 0)), Is.False, "not the row's first value");
            Assert.That(Color(new EquipColor(A, Mixed, C, Own, 0)), Is.False, "not the row's second value");
            Assert.That(Color(new EquipColor(A, B, Mixed, Own, 0)), Is.False, "not the row's third value");
            Assert.That(Color(new EquipColor(A, B, C, Own, 2)), Is.False, "past the last row");
            Assert.That(Color(new EquipColor(A, B, C, Own, -1)), Is.False, "no row");
        });
    }

    [Test]
    public void AColorOfAnotherPalette_IsOfferedOnlyWhenTheWornColorIsOfIt() {
        var color = new EquipColor(B, C, A, Other, 0);
        Assert.Multiple(() => {
            Assert.That(Color(color), Is.False);
            Assert.That(Color(color, new EquipColor(A, A, A, Other, 9)), Is.True);
        });
    }

    [Test]
    public void ATrophyColor_NeedsItsFeature_AndAFaceTakesItsEyeValues() {
        var normal = new EquipColor(A, default, C, LookRules.TrophyPaletteId, 7);
        var eye = new EquipColor(Eye, default, B, LookRules.TrophyPaletteId, 7);
        Assert.Multiple(() => {
            Assert.That(Color(normal), Is.False, "feature off");
            Assert.That(Color(normal, features: MixAndTrophies), Is.True);
            Assert.That(Color(eye, features: MixAndTrophies), Is.False, "a hair has no eyes");
            Assert.That(Color(eye, features: MixAndTrophies, slot: EquipSlot.FA), Is.True);
        });
    }

    [Test]
    public void AMixedColor_NeedsAnItemThatTakesOne_AndKeepsTheSecondValue() {
        var mixed = new EquipColor(Mixed, B, Mixed, 0);
        Assert.Multiple(() => {
            Assert.That(Color(mixed), Is.True);
            Assert.That(Color(mixed, free: false), Is.False, "the item takes no mixed color");
            Assert.That(Color(mixed, features: None), Is.False, "feature off");
            Assert.That(Color(new EquipColor(A, Mixed, C, 0)), Is.False, "the second value cannot be mixed");
            Assert.That(Color(new EquipColor(A, Mixed, C, 0), new EquipColor(A, Mixed, A, 0)), Is.True, "it stays from the worn color");
        });
    }

    // An item that has a color or a place no dialog offers any more keeps it: only a changed value is checked.
    [Test]
    public void WhatTheItemHas_StaysAllowed() {
        var old = new EquipColor(Mixed, Mixed, Mixed, 77, 99);
        ItemMetadata hair = Item(EquipSlot.HR, new ItemMetadataLook(Own, false) { Hair = new HairLook([new LookSize(0.5f, 1f, [])], [], false) });
        var worn = new HairAppearance(old, 9f, new Vector3(500, 0, 0), default, 0f);
        Assert.Multiple(() => {
            Assert.That(Color(old, old, free: false), Is.True);
            Assert.That(LookRules.IsPlaceOffered(worn.Clone(), worn, hair), Is.True);
            Assert.That(LookRules.IsPlaceOffered(new HairAppearance(old, 0.7f, new Vector3(500, 0, 0), default, 0f), worn, hair), Is.True, "one size changed");
            Assert.That(LookRules.IsPlaceOffered(new HairAppearance(old, 8f, new Vector3(500, 0, 0), default, 0f), worn, hair), Is.False);
            Assert.That(LookRules.IsPlaceOffered(worn.Clone(), null, hair), Is.False, "a new item");
        });
    }

    // Data ingested before the limits existed, and rows of a pack that is not the client's, refuse no color for its values.
    [Test]
    public void WithoutTheClientsData_NothingIsRefused() {
        var strange = new EquipColor(Mixed, Mixed, Mixed, 77, 99);
        var packRows = Palettes with { ClientRows = false };
        Assert.Multiple(() => {
            Assert.That(LookRules.IsOffered(new HairAppearance(strange, 9f), null, Item(EquipSlot.HR, null), Palettes, Mix), Is.True);
            Assert.That(Color(new EquipColor(Mixed, Mixed, Mixed, Own, 1), palettes: packRows), Is.True);
            Assert.That(Color(strange, palettes: packRows), Is.False, "still not a palette of the item");
            Assert.That(LookRules.IsOffered(new HairAppearance(strange, float.NaN), null, Item(EquipSlot.HR, null), Palettes, Mix), Is.False);
        });
    }

    // Every mix of an old and a new ingest: an item without its limits takes any value, a palette table without the client's
    // mark takes any value of a palette the item has.
    [Test]
    public void AnOldTableBesideANewOne_RefusesNoOfferedOrOldValue([Values] bool oldItems, [Values] bool oldPalettes) {
        ColorPaletteTable palettes = Palettes with { ClientRows = !oldPalettes };
        ItemMetadata hair = Item(EquipSlot.HR, oldItems ? null : new ItemMetadataLook(Own, true) { Hair = new HairLook([new LookSize(0.5f, 1f, [])], [], false) });
        bool Offered(HairAppearance look) => LookRules.IsOffered(look, null, hair, palettes, Mix);
        Assert.Multiple(() => {
            Assert.That(Offered(new HairAppearance(new EquipColor(A, B, C, Own, 0), 0.7f, frontLength: 0.7f)), Is.True, "offered");
            Assert.That(Offered(new HairAppearance(new EquipColor(Mixed, B, Mixed, 0), 0.7f, frontLength: 0.7f)), Is.True, "mixed");
            Assert.That(Offered(new HairAppearance(new EquipColor(A, Mixed, C, Own, 0), 0.7f, frontLength: 0.7f)), Is.EqualTo(oldItems || oldPalettes), "another row's values");
            Assert.That(Offered(new HairAppearance(new EquipColor(A, B, C, Own, 0), 7f, frontLength: 0.7f)), Is.EqualTo(oldItems), "too long");
        });
    }

    [TestCase(0.5f, 1f, true)]
    [TestCase(0.499f, 1f, true, Description = "within float error of the end")]
    [TestCase(0.495f, 1f, false)]
    [TestCase(1.005f, 1f, false)]
    [TestCase(0.3f, 1f, true, Description = "a value a new hair starts with, outside the slider")]
    [TestCase(0.8f, 1.5f, true, Description = "the front part's own list")]
    [TestCase(0.8f, 1.51f, false)]
    [TestCase(1.5f, 1f, false, Description = "the front part's list is not the back part's")]
    public void AHairSize_IsWithinItsSlider(float back, float front, bool offered) {
        ItemMetadata hair = Item(EquipSlot.HR, new ItemMetadataLook(Own, true) {
            Hair = new HairLook([new LookSize(0.5f, 1f, [0.3f, 1f]), new LookSize(1f, 1.5f, [])], [], false),
        });

        Assert.That(LookRules.IsPlaceOffered(new HairAppearance(default, back, frontLength: front), null, hair), Is.EqualTo(offered));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AHairPart_IsAtAPreset_OrWhereItCanBeDragged(bool movable) {
        var place = new LookPlace(new Vector3(10, 20, 30), new Vector3(40, 50, 60));
        ItemMetadata hair = Item(EquipSlot.HR, new ItemMetadataLook(Own, true) { Hair = new HairLook([], [place], movable) });

        bool Offered(Vector3 position, Vector3 rotation) => LookRules.IsPlaceOffered(new HairAppearance(default, 1f, position, rotation, 1f), null, hair);

        Assert.Multiple(() => {
            Assert.That(Offered(default, default), Is.True);
            Assert.That(Offered(place.Position, place.Rotation), Is.True);
            Assert.That(Offered(place.Position, default), Is.EqualTo(movable));
            Assert.That(Offered(new Vector3(0, 0, 150), new Vector3(180, 90, -180)), Is.EqualTo(movable));
            Assert.That(Offered(new Vector3(0, 0, 151), default), Is.False);
        });
    }

    [TestCase(0.1f, 0.1f, 0.2f, 0f, true, true, true)]
    [TestCase(0.1f, 0.1f, 0.2f, 0f, false, true, false, Description = "not movable")]
    [TestCase(0.3f, 0.2f, 0.2f, 1f, false, false, true, Description = "a preset")]
    [TestCase(0.3f, 0.2f, 0.2f, 2f, false, false, false, Description = "not turnable")]
    [TestCase(0.3f, 0.2f, 0.2f, 12f, false, true, true, Description = "turned on past a full turn")]
    [TestCase(-0.5f, 0.5f, 0.45f, 0f, true, true, true)]
    [TestCase(-0.51f, 0.5f, 0.45f, 0f, true, true, false, Description = "off the face")]
    [TestCase(0f, 0f, 0.46f, 0f, true, true, false, Description = "too large")]
    [TestCase(0f, 0f, 0.145f, 0f, true, true, true, Description = "saved while the end of a drag squeezes it")]
    [TestCase(0f, 0f, 0.145f, 0f, false, true, false, Description = "one that is not dragged has no squeeze")]
    [TestCase(0f, 0f, 0.142f, 0f, true, true, false, Description = "too small")]
    public void AMakeup_IsWhereItCanBePut(float x, float y, float size, float angle, bool movable, bool turnable, bool offered) {
        ItemMetadata makeup = Item(EquipSlot.FD, new ItemMetadataLook(Own, true) {
            Decal = new DecalLook(new LookSize(0.18f, 0.45f, [0.2f]), [new Vector3(0.3f, 0.2f, 1f)], movable, turnable),
        });

        Assert.That(LookRules.IsPlaceOffered(new DecalAppearance(default, x, y, size, angle), null, makeup), Is.EqualTo(offered));
    }

    // A makeup worn at a size outside its range (an old one, or one saved in an earlier squeeze) is squeezed from that size.
    [TestCase(0.9f, 0.72f, true, true)]
    [TestCase(0.9f, 0.8f, true, true)]
    [TestCase(0.9f, 0.71f, true, false, Description = "smaller than the squeeze makes it")]
    [TestCase(0.9f, 0.91f, true, false, Description = "larger than it is")]
    [TestCase(0.9f, 0.72f, false, false, Description = "one that is not dragged has no squeeze")]
    [TestCase(0.15f, 0.12f, true, true)]
    [TestCase(0.15f, 0.118f, true, false)]
    public void AMakeup_IsSqueezedFromTheSizeItHas(float worn, float size, bool movable, bool offered) {
        ItemMetadata makeup = Item(EquipSlot.FD, new ItemMetadataLook(Own, true) { Decal = new DecalLook(new LookSize(0.18f, 0.45f, [0.2f]), [], movable, false) });

        Assert.That(LookRules.IsPlaceOffered(new DecalAppearance(default, 0.1f, 0.1f, size, 0f), new DecalAppearance(default, 0.1f, 0.1f, worn, 0f), makeup), Is.EqualTo(offered));
    }

    // The angles the client reads back from the matrix of a set of angles (Matrix3::ToEulerAnglesXYZ), with its own arctangent.
    private static Vector3 ThroughTheMatrix(Vector3 degrees) {
        Vector3 angles = degrees * (MathF.PI / 180f);
        Matrix4x4 turn = Matrix4x4.CreateRotationX(angles.X) * Matrix4x4.CreateRotationY(angles.Y) * Matrix4x4.CreateRotationZ(angles.Z);
        float y = -MathF.Asin(Math.Clamp(turn.M13, -1f, 1f));
        const float right = MathF.PI / 2f - RightAngle;
        Vector3 back = y >= right ? new Vector3(FastAtan2(turn.M21, turn.M22), y, 0f)
            : y <= -right ? new Vector3(-FastAtan2(turn.M21, turn.M22), y, 0f)
            : new Vector3(FastAtan2(turn.M23, turn.M33), y, FastAtan2(turn.M12, turn.M11));
        return back * (180f / MathF.PI);

        static float FastAtan2(float y, float x) {
            if (y == 0f) {
                return x >= 0f ? 0f : MathF.PI;
            }
            bool steep = MathF.Abs(y) > MathF.Abs(x);
            float z = steep ? x / y : y / x, z2 = z * z;
            float result = ((((0.0208351f * z2 - 0.0851330f) * z2 + 0.1801410f) * z2 - 0.3302995f) * z2 + 0.9998660f) * z;
            if (steep) {
                return MathF.CopySign(MathF.PI / 2f, y) - result;
            }
            return x < 0f ? result + MathF.CopySign(MathF.PI, y) : result;
        }
    }

    // The editor of a hair in parts writes the angles of a part back from its matrix: another set of angles of the same turn.
    // It is the worn or the preset place still, for a hair whose parts cannot be moved too.
    [Test]
    public void AHairPart_ReadBackFromItsMatrix_IsWhereItWas([Values] bool preset) {
        var wrong = new List<string>();
        int other = 0;
        for (int x = -180; x <= 180; x += 30) {
            for (int y = -180; y <= 180; y += 30) {
                for (int z = -180; z <= 180; z += 30) {
                    var position = new Vector3(10, 20, 30);
                    var turn = new Vector3(x, y, z);
                    ItemMetadata hair = Item(EquipSlot.HR, new ItemMetadataLook(Own, true) { Hair = new HairLook([], preset ? [new LookPlace(position, turn)] : [], false) });
                    HairAppearance? worn = preset ? null : new HairAppearance(default, 1f, position, turn, 1f);
                    Vector3 back = ThroughTheMatrix(turn);
                    other += Vector3.Distance(back, turn) > 1f ? 1 : 0;
                    bool Offered(Vector3 rotation) => LookRules.IsPlaceOffered(new HairAppearance(default, 1f, position, rotation, 1f), worn, hair);
                    if (!Offered(back)) {
                        wrong.Add($"{turn} came back as {back}");
                    }
                    if (Offered(back + new Vector3(0, 1, 0))) {
                        wrong.Add($"{turn} turned on by a degree");
                    }
                }
            }
        }
        Assert.That(wrong, Is.Empty, string.Join("\n", wrong.Take(20)));
        Assert.That(other, Is.GreaterThan(500), "turns that came back with other numbers");
    }

    private static bool Cap(CapLook look, CapAppearance cap, CapAppearance? worn = null) =>
        LookRules.IsPlaceOffered(cap, worn, Item(EquipSlot.CP, new ItemMetadataLook(Own, true) { Cap = look }));

    [Test]
    public void AHat_TurnsWithinItsEnds_AndStaysOnItsHead() {
        var look = new CapLook(null, [], [], new Vector3(-15, -15, -180), new Vector3(15, 15, 180), false);
        Assert.Multiple(() => {
            Assert.That(Cap(look, new CapAppearance(default, position4: new Vector3(15, -15, 180), unknown: 1f)), Is.True);
            Assert.That(Cap(look, new CapAppearance(default, position4: new Vector3(15.1f, 0, 0), unknown: 1f)), Is.False);
            Assert.That(Cap(look, new CapAppearance(default, position4: new Vector3(0, 0, -180.1f), unknown: 1f)), Is.False);
            Assert.That(Cap(look, new CapAppearance(default, position3: new Vector3(1, 0, 0), unknown: 1f)), Is.False, "not put on the hair");
            Assert.That(Cap(look, new CapAppearance(default, position1: new Vector3(1, 0, 0), unknown: 1f)), Is.False, "no preset");
            Assert.That(Cap(look, new CapAppearance(default, unknown: 1.3f)), Is.False, "it has one size");
            Assert.That(Cap(look, new CapAppearance(default)), Is.True, "a hat made without its model's values");
        });
    }

    [Test]
    public void AHatPutOnTheHair_TakesItsPlacesTurnAndSize() {
        var look = new CapLook(null, [], [], new Vector3(0, 0, -180), new Vector3(0, 0, 180), true);
        Assert.Multiple(() => {
            Assert.That(Cap(look, new CapAppearance(default, position3: new Vector3(35.1f, 14.6f, 25.3f), position4: new Vector3(25.4f, -10.9f, -18.2f), unknown: 1f)), Is.True);
            Assert.That(Cap(look, new CapAppearance(default, position3: new Vector3(0, 151, 0), unknown: 1f)), Is.False);
            Assert.That(Cap(look, new CapAppearance(default, unknown: 2.1f)), Is.False);
        });
    }

    [TestCase(0f, true)]
    [TestCase(1.3f, true)]
    [TestCase(1.31f, false)]
    [TestCase(-0.1f, false)]
    public void AHatWithASlider_IsSizedByIt(float size, bool offered) {
        var look = new CapLook(new LookSize(0f, 1.3f, [0.2f, 1.3f]), [], [], default, default, false);

        Assert.That(Cap(look, new CapAppearance(default, unknown: size)), Is.EqualTo(offered));
    }
}
