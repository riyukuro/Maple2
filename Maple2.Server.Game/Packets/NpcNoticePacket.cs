using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;

namespace Maple2.Server.Game.Packets;

public static class NpcNoticePacket {
    private enum Command : byte {
        Announce = 0,
        TargetEffect = 1,
        Animation = 2, // play animation?
        SidePopup = 3,
    }

    public static ByteWriter Announce(string message, int duration) {
        var pWriter = Packet.Of(SendOp.NpcNotice);
        pWriter.Write<Command>(Command.Announce);
        pWriter.WriteUnicodeString(message);
        pWriter.WriteInt(duration);

        return pWriter;
    }

    public static ByteWriter TargetEffect(int targetId, string effect) {
        var pWriter = Packet.Of(SendOp.NpcNotice);
        pWriter.Write<Command>(Command.TargetEffect);
        pWriter.WriteInt(targetId);
        pWriter.WriteUnicodeString(effect);

        return pWriter;
    }

    public static ByteWriter Animation(int objectId, string sequence) {
        var pWriter = Packet.Of(SendOp.NpcNotice);
        pWriter.Write<Command>(Command.Animation);
        pWriter.WriteInt(objectId);
        pWriter.WriteUnicodeString(sequence);

        return pWriter;
    }

    // NpcNotice mode 3 (CSceneStateGame::OnNpcNotice, scenestategame.cpp:9145-9196) reads u8 kind, i32, four narrow strings and a
    // unicode text; UISidePopupTalk::AddPopup (uisidepopuptalk_1.cpp:316-324) hands them to the movie as, in order: type = kind,
    // duration = the i32 (the client's reader calls it npc id; the popup shows it for that many ms), movie = the first string
    // (the usm clip of a movie popup; an AI node has none), illust, voice, sound, msg = the unicode text (a "$key$" is resolved
    // by the client's stringNpcAi table, so the AI node's script goes out as written).
    public static ByteWriter SidePopup(NodePopupType type, int duration, string illustration, string voice, string script, string sound = "") {
        var pWriter = Packet.Of(SendOp.NpcNotice);
        pWriter.WriteByte((byte) Command.SidePopup);
        pWriter.WriteByte((byte) type);
        pWriter.WriteInt(duration);
        pWriter.WriteString(); // movie
        pWriter.WriteString(illustration);
        pWriter.WriteString(voice);
        pWriter.WriteString(sound);
        pWriter.WriteUnicodeString(script);

        return pWriter;
    }
}
