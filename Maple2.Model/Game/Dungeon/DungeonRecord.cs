using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Tools;

namespace Maple2.Model.Game.Dungeon;

public class DungeonRecord : IByteSerializable {
    public readonly int DungeonId;
    public byte UnionSubClears { get; set; }
    public byte UnionClears { get; set; }
    public long UnionSubCooldownTimestamp { get; set; }
    public long UnionCooldownTimestamp { get; set; }
    public long CooldownTimestamp { get; set; }
    public long ClearTimestamp { get; set; }
    public int TotalClears { get; set; }
    public short LifetimeRecord { get; set; }
    public short CurrentRecord { get; set; }
    public byte ExtraSubClears { get; set; }
    public byte ExtraClears { get; set; }
    // When the event reward count ExtraClears ends (the client's m_extraCount expire).
    public long ExtraCooldownTimestamp { get; set; }
    public DungeonRecordFlag Flag { get; set; }

    // The season score of a room without one: to the global client 0 is a score, so its records start at -1 there.
    public static short NoSeasonScore => (short) (ClientVersion.IsGms2 ? -1 : 0);

    public DungeonRecord(int dungeonId) {
        DungeonId = dungeonId;
        LifetimeRecord = -1;
        CurrentRecord = NoSeasonScore;
    }

    public void WriteTo(IByteWriter writer) {
        writer.WriteInt(DungeonId);
        writer.WriteLong(UnionCooldownTimestamp);
        writer.WriteByte(UnionClears);
        writer.WriteByte(UnionSubClears);
        writer.WriteLong(UnionSubCooldownTimestamp);
        writer.WriteByte(ExtraSubClears);
        writer.WriteByte(ExtraClears);
        writer.WriteLong(ExtraCooldownTimestamp);
        writer.WriteInt(TotalClears);
        writer.WriteShort(LifetimeRecord);
        if (ClientVersion.IsGms2) { // the global client reads the expiry first, the order KMS had before build 2512
            writer.WriteLong(CooldownTimestamp);
            writer.WriteShort(CurrentRecord);
        } else {
            writer.WriteShort(CurrentRecord);
            writer.WriteLong(CooldownTimestamp);
        }
        writer.Write<DungeonRecordFlag>(Flag);
    }
}
