using System.Numerics;
using Maple2.File.Parser.Xml.Item;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Utils;

/// <summary>
/// What the client lets a player set on an item (<see cref="ItemMetadataLook"/>), from the item's &lt;customize&gt; and its
/// model's first slot, the ones its editors read (ItemModelHead::Load, commonfiles/itemdatastruct.cpp:924-957; ModelGroup
/// 0 in CHairExtraData, CDecalExtraData and CCapExtraData, itemextradata.cpp).
/// </summary>
public static class ItemLooks {
    /// <summary>Null for an item without a slot: nothing to wear.</summary>
    public static ItemMetadataLook? Of(ItemData data) {
        if (data.slots.slot.FirstOrDefault(slot => !string.IsNullOrEmpty(slot.name)) is not { } slot) {
            return null;
        }
        Customize customize = data.customize;
        LookSize[] sizes = slot.scale.Select(scale => new LookSize(scale.min, scale.max, scale.value ?? [])).ToArray();
        LookPlace[] places = slot.asset.SelectMany(asset => asset.custom).Select(custom => new LookPlace(custom.position, custom.rotation)).Distinct().ToArray();
        var look = new ItemMetadataLook(customize.colorPalette, customize.color != 0 && customize.colorPalette != 0);
        switch (slot.name.ToUpperInvariant()) {
            case "HR":
                return look with { Hair = new HairLook(sizes, places, customize.HR?.pony > 0) };
            case "FD":
                // The client keeps the decal block of the last FD slot (ItemModelData::Load, itemdatastruct.cpp:2000-2016).
                Vector3[] decals = data.slots.slot.Last(last => last.name == slot.name).decal.custom
                    .Select(custom => new Vector3(custom.position.X, custom.position.Y, custom.rotation.Z)).Distinct().ToArray();
                return look with { Decal = new DecalLook(sizes.FirstOrDefault(), decals, customize.FD?.translation > 0, customize.FD?.rotation > 0) };
            case "CP":
                (Vector3 min, Vector3 max) = Turns(slot.asset.SelectMany(asset => asset.userrotation));
                return look with {
                    Cap = new CapLook(sizes.FirstOrDefault(), places,
                        slot.asset.SelectMany(asset => Mapper.ItemMapper.CapPoints(asset.userrotation)).Distinct().ToArray(),
                        min, max, customize.CP?.attach > 0),
                };
            default:
                return look;
        }
    }

    private static (Vector3 Min, Vector3 Max) Turns(IEnumerable<Slot.UserRotation> rotations) {
        Vector3 min = default, max = default;
        foreach (Slot.UserRotation rotation in rotations) {
            int axis = rotation.axis?.ToLowerInvariant() switch { "x" => 0, "y" => 1, "z" => 2, _ => -1 };
            if (axis < 0) {
                continue;
            }
            min[axis] = Math.Min(min[axis], rotation.min);
            max[axis] = Math.Max(max[axis], rotation.max);
        }
        return (min, max);
    }
}
