using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Tools;

namespace Maple2.Server.Game.Packets;

public static class RoomStageDungeonPacket {
    private enum Command : byte {
        Set = 0,
        Clear = 1,
    }

    // OnRoomStageDungeon case 0 (networkservice.cpp:1085) reads an int, a byte and a bool, then calls CreateStage.
    public static ByteWriter Set(int dungeonId, byte flag = 0, bool enabled = false) {
        var pWriter = Packet.Of(SendOp.RoomStageDungeon);
        pWriter.WriteByte((byte) Command.Set);
        pWriter.WriteInt(dungeonId);
        pWriter.WriteByte(flag);
        pWriter.WriteBool(enabled);
        if (ClientVersion.IsGms2) {
            pWriter.WriteInt(); // the global client reads one int more (0x140b5fe71), 0 in every recorded packet
        }

        return pWriter;
    }

    // OnRoomStageDungeon case 1 (networkservice.cpp:1092) calls ClearStage; the original server sends a trailing
    // int32 (0) which the GMS2 client reads before clearing the stage and the KMS2 client ignores.
    public static ByteWriter Clear() {
        var pWriter = Packet.Of(SendOp.RoomStageDungeon);
        pWriter.WriteByte((byte) Command.Clear);
        pWriter.WriteInt();

        return pWriter;
    }
}
