using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Tools;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Core.Packets.Helper;

public static class EquipPacketHelper {
    // The Korean client has a slot as its number, the global one as its name (GetSlotType looks the number up).
    public static void WriteSlot(this IByteWriter writer, EquipSlot slot) {
        if (ClientVersion.IsGms2) {
            writer.WriteUnicodeString(slot is EquipSlot.Unknown ? string.Empty : slot.ToString());
            return;
        }
        writer.Write<EquipSlot>(slot);
    }

    // A name that is no slot's reads as Unknown.
    public static EquipSlot ReadSlot(this IByteReader reader) {
        if (!ClientVersion.IsGms2) return reader.Read<EquipSlot>();
        return SlotOf(reader.ReadUnicodeString());
    }

    private static readonly Dictionary<string, EquipSlot> Names = Enum.GetValues<EquipSlot>()
        .Where(slot => slot is not EquipSlot.Unknown).ToDictionary(slot => slot.ToString());

    public static EquipSlot SlotOf(string name) => Names.TryGetValue(name, out EquipSlot slot) ? slot : EquipSlot.Unknown;

    public static void WriteEquip(this IByteWriter writer, Item equip) {
        writer.WriteInt(equip.Id);
        writer.WriteLong(equip.Uid);
        writer.WriteSlot(equip.EquipSlot());
        writer.WriteInt(equip.Rarity);
        writer.WriteClass<Item>(equip);
    }

    public static void WriteBadge(this IByteWriter writer, Item badge) {
        if (badge.Badge == null) {
            throw new ArgumentNullException(nameof(badge.Badge));
        }

        writer.Write<BadgeType>(badge.Badge.Type);
        writer.WriteInt(badge.Id);
        writer.WriteLong(badge.Uid);
        writer.WriteInt(badge.Rarity);
        writer.WriteClass<Item>(badge);
    }
}
