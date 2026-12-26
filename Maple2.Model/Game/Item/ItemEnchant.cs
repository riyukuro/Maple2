using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Tools;

namespace Maple2.Model.Game;

// What the Peachy tries of an item's current exp really took from the bag, and the exp they made.
public readonly record struct PeachySpent(int Exp, int Onyx, int ChaosOnyx, int Crystal) {
    public int Of(ItemTag tag) => tag switch {
        ItemTag.Onix => Onyx,
        ItemTag.ChaosOnix => ChaosOnyx,
        ItemTag.CrystalPiece => Crystal,
        _ => 0,
    };
}

public sealed class ItemEnchant : IByteSerializable, IByteDeserializable {
    public static readonly ItemEnchant Default = new ItemEnchant();

    public int Enchants { get; set; }
    private int enchantExp;
    public int EnchantExp {
        get => enchantExp;
        set {
            enchantExp = value;
            if (value <= 0) {
                Spent = default;
            }
        }
    }
    // The materials spent on EnchantExp, cleared with it. They are kept as amounts and not worked out from the item at
    // the payback: the exp can move to a dearer item (an exchange scroll), and a sale takes less. Exp beyond Spent.Exp
    // is older than this record: it was made while every item cost the same. Server only, never sent.
    public PeachySpent Spent { get; private set; }
    public int OlderExp => Math.Max(0, EnchantExp - Spent.Exp);
    // Enchant based peachy charges, otherwise always require 10 charges
    public byte EnchantCharges { get; set; }
    public int Charges { get; set; }

    public readonly Dictionary<BasicAttribute, BasicOption> BasicOptions;

    public ItemEnchant(int enchants = 0, int enchantExp = 0, byte enchantCharges = 1, int charges = 0,
                       Dictionary<BasicAttribute, BasicOption>? basicOptions = null, PeachySpent spent = default) {
        Enchants = enchants;
        Spent = spent;
        EnchantExp = enchantExp;
        EnchantCharges = enchantCharges;
        Charges = charges;
        BasicOptions = basicOptions ?? new Dictionary<BasicAttribute, BasicOption>();
    }

    public ItemEnchant Clone() {
        return new ItemEnchant(Enchants, EnchantExp, EnchantCharges, Charges, new Dictionary<BasicAttribute, BasicOption>(BasicOptions), Spent);
    }

    // The exp of one Peachy try and the materials it took.
    public void AddPeachyExp(int gain, IReadOnlyCollection<IngredientInfo> taken) {
        EnchantExp += gain;
        Spent = new PeachySpent(Spent.Exp + gain, Spent.Onyx + Taken(ItemTag.Onix), Spent.ChaosOnyx + Taken(ItemTag.ChaosOnix),
            Spent.Crystal + Taken(ItemTag.CrystalPiece));

        int Taken(ItemTag tag) => taken.Where(material => material.Tag == tag).Sum(material => material.Amount);
    }

    public void WriteTo(IByteWriter writer) {
        writer.WriteInt(Enchants);
        writer.WriteInt(EnchantExp);
        writer.WriteByte(EnchantCharges);

        // Unk_EnchantHistory::Read (itemenchantinfo.cpp:28): i64, i32, i32, bool, i32
        writer.WriteLong();
        writer.WriteInt();
        writer.WriteInt();
        // The bool is not "tradeable". The client's own default is true (Reset, itemenchantinfo.cpp:17), and
        // while it is false the client refuses, whatever the transfer flags say, to destroy the item
        // (itemsocketsystemutil.cpp:2316), to trade it (:2440), to list it on the black market (:2468) and to
        // repack it (itemrepackingscrolldata.cpp:154), and hides the repack count line of the tooltip
        // (astooltip.cpp:3524). The server has no state that locks an item this way, so it is always true.
        writer.WriteBool(true);
        writer.WriteInt(Charges);

        writer.WriteByte((byte) BasicOptions.Count);
        foreach ((BasicAttribute type, BasicOption option) in BasicOptions) {
            writer.WriteInt(type.ClientStat());
            if (ClientVersion.IsGms2) {
                option.WriteGms2(writer, BasicOption.IsRatio(type));
            } else {
                writer.Write<BasicOption>(option);
            }
        }
    }

    public void ReadFrom(IByteReader reader) {
        Enchants = reader.ReadInt();
        EnchantExp = reader.ReadInt();
        EnchantCharges = reader.ReadByte();
        reader.ReadLong();
        reader.ReadInt();
        reader.ReadInt();
        reader.ReadBool();
        Charges = reader.ReadInt();

        byte count = reader.ReadByte();
        for (int i = 0; i < count; i++) {
            BasicAttribute type = BasicAttributeIds.ServerStat(reader.ReadInt());
            BasicOptions[type] = reader.Read<BasicOption>();
        }
    }
}
