using System.Numerics;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;

namespace Maple2.Model.Validators;

/// <summary>
/// Whether a color, size or place a client sends for a hair, face, makeup, hat or dyed item is one its dialogs offer: a
/// palette's row, a color mixed within the item's flags, a value between the ends of the item's slider, a preset, or a
/// place the item can be dragged to (<see cref="ItemMetadataLook"/>). A value the item already has always passes, so an
/// item keeps what it was given before. An item without that data (ingested before it existed) is not checked.
/// </summary>
public static class LookRules {
    // The palette of the colors trophies open (NaColorSystem): offered for every item beside its own.
    public const int TrophyPaletteId = 100000000;
    // The item whose palette the skin page shows (uibeautyshopdialog.cpp:1052).
    public const int SkinItemId = 10100001;
    public const string FreeColorFeature = "EnableCustomColor";
    public const string TrophyPaletteFeature = "NaColorSystem";

    // The client computes its values in floats from the same ends; a slider's end may come back this far off.
    private const float Tolerance = 0.001f;
    // Two turns this close in every value of their matrices are the same to the eye (about a tenth of a degree). The client
    // takes the angles of a hair part from its matrix with a fast arctangent and an arcsine in floats.
    private const float TurnTolerance = 0.002f;
    // A place on the face's texture, from its middle (CMakeupController, u - 0.5 and v - 0.5).
    public const float FaceReach = 0.5f;
    // A dragged hair part or hat is put on the hair of the wearer. Chosen here: one block (150) each way from the node it
    // hangs on, more than any hair is wide; the presets reach 58.
    public const float HairReach = 150f;
    // The size a dragged hat takes from the place it is put on; 1 on every body.
    public const float AttachedSize = 2f;
    private const float FullTurn = 360f;
    // The end of a drag squeezes a makeup to this part of its size and back in 0.35 s (CMakeupController::vfunc_33 and
    // UpdateScaleAnimation, makeupcontroller.cpp:353 and 515), and one saved in that time is sent with the size it has then.
    public const float MakeupSqueeze = 0.8f;

    /// <param name="wornItem">The item worn while the shop is open: its window goes on with that item's palette.</param>
    public static bool IsOffered(ItemAppearance look, ItemAppearance? worn, ItemMetadata item, ColorPaletteTable palettes, FeatureTable features,
                                 ItemMetadata? wornItem = null) =>
        IsColorOffered(look.Color, worn?.Color, item, palettes, features, wornItem) && IsPlaceOffered(look, worn, item);

    public static bool IsColorOffered(EquipColor color, EquipColor? worn, ItemMetadata item, ColorPaletteTable palettes, FeatureTable features,
                                      ItemMetadata? wornItem = null) {
        // A zeroed record (index 0, no palette) says no color as well: MS2Godot sent it for an item without a palette.
        if (color.Equals(EquipColor.None) || color.Equals(default(EquipColor)) || color.Equals(worn) || item.Customize.Look is not { } look) {
            return true;
        }
        var offered = new List<int> { look.ColorPalette, item.Customize.ColorPalette };
        if (worn is { PaletteId: > 0 } old) {
            offered.Add(old.PaletteId);
        }
        // The shop's window takes its palette from the item worn when it opened and keeps it for every item shown after
        // (SetPalette(GetPaletteId(..)), uibeautyshopdialog.cpp:1655).
        if (wornItem != null) {
            offered.Add(wornItem.Customize.Look?.ColorPalette ?? 0);
            offered.Add(wornItem.Customize.ColorPalette);
        }
        if (features.IsOn(TrophyPaletteFeature)) {
            offered.Add(TrophyPaletteId);
        }

        // A mixed color has no palette and no index (CItemExtraData::SetSlotRgbComponent, itemextradata.cpp:334). The
        // dialogs mix the first and the third channel; the second stays as the color before it had it.
        if (color.PaletteId == 0 && color.Index == -1) {
            return look.FreeColor && features.IsOn(FreeColorFeature)
                && (!palettes.ClientRows || color.Secondary == default || color.Secondary == worn?.Secondary
                    || offered.Any(id => palettes.Entries.TryGetValue(id, out IReadOnlyDictionary<int, ColorPaletteTable.Entry>? rows)
                        && rows.Values.Any(row => row.Secondary == color.Secondary)));
        }
        if (color.PaletteId <= 0 || !offered.Contains(color.PaletteId)) {
            return false;
        }
        if (!palettes.ClientRows) {
            return true;
        }
        if (!palettes.Entries.TryGetValue(color.PaletteId, out IReadOnlyDictionary<int, ColorPaletteTable.Entry>? palette)
            || !palette.TryGetValue(color.Index, out ColorPaletteTable.Entry? entry) || color.Secondary != entry.Secondary) {
            return false;
        }
        // A face takes a trophy color's eye values (CItemExtraData::SetSlotColor, itemextradata.cpp:310).
        return color.Primary == entry.Primary && color.Tertiary == entry.Tertiary
            || item.SlotNames.FirstOrDefault(EquipSlot.Unknown) == EquipSlot.FA && entry.EyePrimary is { } primary
            && entry.EyeTertiary is { } tertiary && color.Primary == primary && color.Tertiary == tertiary;
    }

    /// <summary>
    /// Whether a skin color is a row of the skin item's palette: its first and second color. The skin page has no other
    /// rows and mixes none (UIBeautyShopDialog, uibeautyshopdialog.cpp:1052-1078).
    /// </summary>
    /// <param name="item">The item <see cref="SkinItemId"/>; without it or its palette nothing is refused.</param>
    /// <param name="worn">The color the character has, which stays its own; none while the character is made.</param>
    /// <param name="row">The palette and row of the color, for its trophy; none for the worn color and one not checked.</param>
    public static bool IsSkinOffered(SkinColor color, SkinColor? worn, ItemMetadata? item, ColorPaletteTable palettes, out EquipColor row) {
        row = EquipColor.None;
        if (worn is { } own && SameSkin(color.Primary, own.Primary) && SameSkin(color.Secondary, own.Secondary) || !palettes.ClientRows || item == null) {
            return true;
        }
        int paletteId = item.Customize.Look?.ColorPalette is > 0 and int look ? look : item.Customize.ColorPalette;
        if (!palettes.Entries.TryGetValue(paletteId, out IReadOnlyDictionary<int, ColorPaletteTable.Entry>? rows) || rows.Count == 0) {
            return true;
        }
        foreach ((int index, ColorPaletteTable.Entry entry) in rows) {
            // MS2Godot's creation page sends the row's third color as the second one.
            if (SameSkin(color.Primary, entry.Primary)
                && (SameSkin(color.Secondary, entry.Secondary) || worn == null && SameSkin(color.Secondary, entry.Tertiary))) {
                row = new EquipColor(entry.Primary, entry.Secondary, entry.Tertiary, paletteId, index);
                return true;
            }
        }
        return false;
    }

    // The client sends a skin color from floats with a full alpha (Customize::Equipment::SendColors, customize.cpp:1420):
    // the alpha is not compared and a channel may come back one off.
    private static bool SameSkin(Color sent, Color own) =>
        Math.Abs(sent.Red - own.Red) <= 1 && Math.Abs(sent.Green - own.Green) <= 1 && Math.Abs(sent.Blue - own.Blue) <= 1;

    /// <summary>The sizes, positions and angles of a hair, makeup or hat.</summary>
    public static bool IsPlaceOffered(ItemAppearance look, ItemAppearance? worn, ItemMetadata item) {
        if (!look.HasFiniteValues()) {
            return false;
        }
        return look switch {
            HairAppearance hair when item.Customize.Look?.Hair is { } model => IsHair(hair, worn as HairAppearance, model),
            DecalAppearance decal when item.Customize.Look?.Decal is { } model => IsDecal(decal, worn as DecalAppearance, model),
            CapAppearance cap when item.Customize.Look?.Cap is { } model => IsCap(cap, worn as CapAppearance, model),
            _ => true,
        };
    }

    // Two parts of size, position and rotation (CHairExtraData::vfunc_5, itemextradata.cpp:656). A hair in one size gives it
    // to both parts (CPonyTailController::vfunc_14, ponytailphysxhelper.cpp:423).
    private static bool IsHair(HairAppearance hair, HairAppearance? worn, HairLook model) {
        LookSize? first = model.Sizes.ElementAtOrDefault(0), second = model.Sizes.ElementAtOrDefault(1);
        return (hair.BackLength == worn?.BackLength || IsSize(hair.BackLength, first))
            && (hair.FrontLength == worn?.FrontLength || IsSize(hair.FrontLength, second) || IsSize(hair.FrontLength, first))
            && IsPart(hair.BackPosition1, hair.BackPosition2, worn?.BackPosition1, worn?.BackPosition2)
            && IsPart(hair.FrontPosition1, hair.FrontPosition2, worn?.FrontPosition1, worn?.FrontPosition2);

        bool IsPart(Vector3 position, Vector3 rotation, Vector3? wornPosition, Vector3? wornRotation) =>
            wornPosition is { } at && wornRotation is { } turned && Within(position - at, 0f) && IsSameTurn(rotation, turned)
            || IsPreset(position, rotation, model.Places)
            || model.Movable && Within(position, HairReach) && Within(rotation, FullTurn);
    }

    // x, y, size and angle (CDecalExtraData::vfunc_5, itemextradata.cpp:512). The angle grows past a full turn as the player
    // turns it on (CMakeupController::vfunc_35), so a turnable makeup takes any.
    private static bool IsDecal(DecalAppearance decal, DecalAppearance? worn, DecalLook model) {
        (float x, float y, float size, float angle) = (decal.Position1, decal.Position2, decal.Position3, decal.Position4);
        bool placed = x == worn?.Position1 && y == worn.Position2 || x == 0f && y == 0f
            || model.Places.Any(place => Near(place.X, x) && Near(place.Y, y))
            || model.Movable && MathF.Abs(x) <= FaceReach + Tolerance && MathF.Abs(y) <= FaceReach + Tolerance;
        bool sized = size == worn?.Position3 || IsSize(size, model.Size) || model.Movable && IsSqueezed(size, model.Size, worn?.Position3);
        return placed && sized
            && (angle == worn?.Position4 || angle == 0f || model.Turnable || model.Places.Any(place => Near(place.Z, angle)));
    }

    // The preset's position and rotation, the dragged position, the angles and the size (CCapExtraData::vfunc_5).
    private static bool IsCap(CapAppearance cap, CapAppearance? worn, CapLook model) {
        bool preset = cap.Position1 == worn?.Position1 && cap.Position2 == worn.Position2 || IsPreset(cap.Position1, cap.Position2, model.Places);
        bool dragged = cap.Position3 == worn?.Position3 || cap.Position3 == Vector3.Zero || model.Attach && Within(cap.Position3, HairReach);
        // A hat put on the hair is turned by the place it is put on, else within its own ends (caprotationcontroller.cpp:277-429).
        bool turned = cap.Position4 == worn?.Position4 || cap.Position4 == Vector3.Zero || model.Attach && Within(cap.Position4, FullTurn)
            || model.Turns.Any(turn => Within(cap.Position4 - turn, 0f)) || InEnds(cap.Position4, model.TurnMin, model.TurnMax);
        bool sized = cap.Unknown == worn?.Unknown || IsSize(cap.Unknown, model.Size) || model.Size == null && cap.Unknown == 0f
            || model.Attach && cap.Unknown is >= 0f and <= AttachedSize;
        return preset && dragged && turned && sized;
    }

    // The slider's range or one of the values a new item starts with; 1 without a list (ModelFloatList::GetRandomValue
    // @0x140544c20), and never below 0 (CHairExtraData::ClampScales).
    private static bool IsSize(float value, LookSize? size) {
        if (size == null) {
            return Near(value, 1f);
        }
        return value >= size.Min - Tolerance && value <= size.Max + Tolerance && value >= 0f
            || size.Values.Any(offered => Near(Math.Max(offered, 0f), value)) || size.Values.Length == 0 && Near(value, 1f);
    }

    // The squeeze starts from the size the makeup has: one of its own sizes, or the worn one's when that lies outside them (an
    // old item, or one saved in an earlier squeeze).
    private static bool IsSqueezed(float value, LookSize? size, float? worn) {
        float smallest = size == null ? 1f : size.Values.Append(size.Min).Min(), largest = size == null ? 1f : size.Values.Append(size.Max).Max();
        return value >= 0f && (From(smallest, largest) || worn is { } has && From(has, has));

        bool From(float least, float most) => value >= least * MakeupSqueeze - Tolerance && value <= most + Tolerance;
    }

    private static bool IsPreset(Vector3 position, Vector3 rotation, LookPlace[] places) =>
        position == Vector3.Zero && rotation == Vector3.Zero
        || places.Any(place => Within(position - place.Position, 0f) && IsSameTurn(rotation, place.Rotation));

    // Whether two sets of angles are one turn. Opening the editor of a hair in parts sets each part through its matrix and reads
    // the angles back from it (SetPartTransformFromMatrix, itemugcmesh.cpp:399): the same turn comes back as other numbers, at
    // a preset of -90 degrees for one, whether or not the player touches the part.
    private static bool IsSameTurn(Vector3 rotation, Vector3 other) {
        if (Within(rotation - other, 0f)) {
            return true;
        }
        if (!Within(rotation, FullTurn)) {
            return false;
        }
        Matrix4x4 difference = Turn(rotation) - Turn(other);
        return new[] { difference.M11, difference.M12, difference.M13, difference.M21, difference.M22, difference.M23, difference.M31, difference.M32, difference.M33 }
            .All(value => MathF.Abs(value) <= TurnTolerance);
    }

    // The matrix the client makes of the angles (Matrix3::FromEulerAnglesXYZ).
    private static Matrix4x4 Turn(Vector3 degrees) {
        Vector3 angles = degrees * (MathF.PI / 180f);
        return Matrix4x4.CreateRotationX(angles.X) * Matrix4x4.CreateRotationY(angles.Y) * Matrix4x4.CreateRotationZ(angles.Z);
    }

    private static bool InEnds(Vector3 value, Vector3 min, Vector3 max) =>
        value.X >= min.X - Tolerance && value.X <= max.X + Tolerance && value.Y >= min.Y - Tolerance && value.Y <= max.Y + Tolerance
        && value.Z >= min.Z - Tolerance && value.Z <= max.Z + Tolerance;

    private static bool Within(Vector3 value, float reach) =>
        MathF.Abs(value.X) <= reach + Tolerance && MathF.Abs(value.Y) <= reach + Tolerance && MathF.Abs(value.Z) <= reach + Tolerance;

    private static bool Near(float a, float b) => MathF.Abs(a - b) <= Tolerance;
}
