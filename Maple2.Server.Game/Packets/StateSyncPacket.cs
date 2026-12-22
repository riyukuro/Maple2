using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Game.Packets;

public static class StateSyncPacket {
    public static void Player(this PoolByteWriter buffer, int playerObjectId, params StateSync[] syncStates) {
        buffer.Write<SendOp>(SendOp.UserSync);
        buffer.WriteInt(playerObjectId);
        buffer.WriteByte((byte) syncStates.Length);
        foreach (StateSync entry in syncStates) {
            buffer.WriteClass<StateSync>(entry);
        }
    }

    public static void Ride(this PoolByteWriter buffer, int playerObjectId, params StateSync[] syncStates) {
        buffer.Write<SendOp>(SendOp.RideSync);
        buffer.WriteInt(playerObjectId);
        buffer.WriteByte((byte) syncStates.Length);
        foreach (StateSync entry in syncStates) {
            buffer.WriteClass<StateSync>(entry);
        }
    }

    // The early copy of one record of Player or Ride (ExtensionCommand.RemoteMotion): only for a connection that
    // agreed on ServerExtension.RemoteMotion.
    public static void Early(this PoolByteWriter buffer, int playerObjectId, StateSync syncState, bool ride) {
        buffer.Write<SendOp>(SendOp.Extension);
        buffer.Write<ExtensionCommand>(ExtensionCommand.RemoteMotion);
        buffer.WriteBool(ride);
        buffer.WriteInt(playerObjectId);
        buffer.WriteClass<StateSync>(syncState);
    }

    public static ByteWriter SyncNumber(byte number) {
        var pWriter = Packet.Of(SendOp.SyncNumber);
        pWriter.WriteByte(number);

        return pWriter;
    }
}
