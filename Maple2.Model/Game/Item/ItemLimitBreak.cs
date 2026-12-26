using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Tools;

namespace Maple2.Model.Game;

public sealed class ItemLimitBreak : IByteSerializable, IByteDeserializable {
    public static readonly ItemLimitBreak Default = new ItemLimitBreak();

    public int Level { get; set; }
    public readonly IDictionary<BasicAttribute, BasicOption> BasicOptions;
    public readonly IDictionary<SpecialAttribute, SpecialOption> SpecialOptions;

    public ItemLimitBreak() {
        BasicOptions = new Dictionary<BasicAttribute, BasicOption>();
        SpecialOptions = new Dictionary<SpecialAttribute, SpecialOption>();
    }

    public ItemLimitBreak Clone() {
        return new ItemLimitBreak(Level, new Dictionary<BasicAttribute, BasicOption>(BasicOptions),
            new Dictionary<SpecialAttribute, SpecialOption>(SpecialOptions));
    }

    public ItemLimitBreak(int level, IDictionary<BasicAttribute, BasicOption> basicOptions,
                          IDictionary<SpecialAttribute, SpecialOption> specialOptions) {
        Level = level;
        BasicOptions = basicOptions;
        SpecialOptions = specialOptions;
    }

    public void WriteTo(IByteWriter writer) {
        writer.WriteInt(Level);

        writer.WriteInt(BasicOptions.Count);
        foreach ((BasicAttribute type, BasicOption option) in BasicOptions) {
            writer.WriteShort(type.ClientStat());
            if (ClientVersion.IsGms2) {
                option.WriteGms2(writer, BasicOption.IsLimitBreakRate(type));
            } else {
                writer.Write<BasicOption>(option);
            }
        }
        writer.WriteInt(ClientVersion.IsGms2 ? SpecialOptions.Keys.Count(SpecialAttributeIds.IsInGms2) : SpecialOptions.Count);
        foreach ((SpecialAttribute type, SpecialOption option) in SpecialOptions) {
            if (ClientVersion.IsGms2 && !type.IsInGms2()) continue;
            writer.WriteShort((short) type);
            if (ClientVersion.IsGms2) {
                option.WriteGms2(writer, type);
            } else {
                writer.WriteInt(option.Value);
            }
        }
    }

    public void ReadFrom(IByteReader reader) {
        Level = reader.ReadInt();

        int statCount = reader.ReadInt();
        for (int i = 0; i < statCount; i++) {
            BasicAttribute type = BasicAttributeIds.ServerStat(reader.ReadShort());
            BasicOptions[type] = reader.Read<BasicOption>();
        }
        int specialCount = reader.ReadInt();
        for (int i = 0; i < specialCount; i++) {
            var type = (SpecialAttribute) reader.ReadShort();
            SpecialOptions[type] = new SpecialOption(reader.ReadInt());
        }
    }
}
