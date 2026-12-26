using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Tools;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Game.Packets;

public static class EnchantScrollPacket {
    private enum Command : byte {
        UseScroll = 0,
        Preview = 1,
        Enchant = 3,
        Reward = 4,
    }

    public static ByteWriter UseScroll(Item item, EnchantScrollMetadata metadata) {
        var pWriter = Packet.Of(SendOp.EnchantScroll);
        pWriter.Write<Command>(Command.UseScroll);
        pWriter.WriteLong(item.Uid);
        pWriter.Write<EnchantScrollType>(metadata.Type);
        // Client UIEnchantScrollDialog m_bDisableBreak: adds s_enchantscroll_desc_disable_break to the description.
        pWriter.WriteBool(metadata.DisableBreak);
        pWriter.WriteInt(metadata.Enchants.Max());
        pWriter.WriteInt(10000); // div 100 = Rate
        pWriter.WriteShort(metadata.MinLevel);
        pWriter.WriteShort(metadata.MaxLevel);
        pWriter.WriteInt(metadata.ItemTypes.Length);
        foreach (int itemType in metadata.ItemTypes) {
            pWriter.WriteInt(itemType);
        }
        pWriter.WriteInt(metadata.Rarities.Length);
        foreach (int rarity in metadata.Rarities) {
            pWriter.WriteInt(rarity);
        }

        if (metadata.Type == EnchantScrollType.Random) {
            pWriter.WriteInt(metadata.Enchants.Min());
            pWriter.WriteInt(metadata.Enchants.Max());
        }

        return pWriter;
    }

    public static ByteWriter Preview(Item item, EnchantScrollType scrollType, IDictionary<BasicAttribute, BasicOption> minOptions, IDictionary<BasicAttribute, BasicOption> maxOptions) {
        var pWriter = Packet.Of(SendOp.EnchantScroll);
        pWriter.Write<Command>(Command.Preview);
        pWriter.WriteLong(item.Uid);
        pWriter.Write<EnchantScrollType>(scrollType);

        switch (scrollType) {
            case EnchantScrollType.Enchant or EnchantScrollType.Restore:
                pWriter.WriteDeltas(minOptions);
                break;
            case EnchantScrollType.Random:
                pWriter.WriteDeltas(minOptions);
                pWriter.WriteDeltas(maxOptions);
                break;
            case EnchantScrollType.Stabilize:
                break;
        }

        return pWriter;
    }

    public static ByteWriter Enchant(Item item) {
        var pWriter = Packet.Of(SendOp.EnchantScroll);
        pWriter.Write<Command>(Command.Enchant);
        pWriter.Write<EnchantScrollError>(EnchantScrollError.s_enchantscroll_ok);
        pWriter.WriteLong(item.Uid);
        pWriter.WriteClass<Item>(item);

        return pWriter;
    }

    public static ByteWriter Error(EnchantScrollError error) {
        var pWriter = Packet.Of(SendOp.EnchantScroll);
        pWriter.Write<Command>(Command.Enchant);
        pWriter.Write<EnchantScrollError>(error);

        return pWriter;
    }

    // Client SceneStateGame OnEnchantScroll mode 4: i32 count, then per item made i32 id and u16 rank (the
    // notice of a magic scroll craft).
    public static ByteWriter Reward(ICollection<(int, short)> entries) {
        var pWriter = Packet.Of(SendOp.EnchantScroll);
        pWriter.Write<Command>(Command.Reward);
        pWriter.WriteInt(entries.Count);
        foreach (var entry in entries) {
            pWriter.WriteInt(entry.Item1);
            pWriter.WriteShort(entry.Item2);
        }

        return pWriter;
    }

    private static void WriteDeltas(this IByteWriter writer, IDictionary<BasicAttribute, BasicOption> options) {
        writer.WriteInt(options.Count);
        foreach ((BasicAttribute attribute, BasicOption delta) in options) {
            writer.WriteShort(attribute.ClientStat());
            if (ClientVersion.IsGms2) {
                // UIEnchantScrollDialog FUN_140f3d5b0: rate, then value, the other way round than in an item's options.
                bool isRate = BasicOption.IsRatio(attribute);
                writer.WriteFloat(isRate ? delta.Value / 1000f : 0f);
                writer.WriteInt(isRate ? 0 : delta.Value);
                continue;
            }
            writer.WriteInt(delta.Value);
        }
    }
}
