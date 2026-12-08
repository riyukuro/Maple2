using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Tools;

namespace Maple2.Model.Game;

// A player blocked from an account's home (the client's HomeBlockInfo).
public class HomeBlockEntry : IByteSerializable {
    public long Id { get; init; }
    public long CharacterId { get; init; }
    public long AccountId { get; init; }
    public string Name { get; init; } = string.Empty;
    public short Level { get; init; }
    public Job Job { get; init; }
    public string Picture { get; init; } = string.Empty;
    public string Memo { get; set; } = string.Empty;

    // HomeBlockInfo::Read (commonstruct_wa.cpp:826-829) + HomeBlockManager::ToBuddy (homeblockmanager.cpp:231-237):
    // m_18 (id), m_20 -> buddy->m_48 (account id), m_28 -> buddy->account and m_byAccount (character id, queried with
    // character id in uipartydialog.cpp:2017/2093/2764).
    public void WriteTo(IByteWriter writer) {
        writer.WriteLong(Id);
        writer.WriteLong(AccountId);
        writer.WriteLong(CharacterId);
        writer.WriteUnicodeString(Name);
        writer.WriteShort(Level);
        writer.WriteInt((int) Job.Code());
        writer.WriteInt((int) Job);
        writer.WriteUnicodeString(Picture);
        writer.WriteUnicodeString(Memo);
    }
}
