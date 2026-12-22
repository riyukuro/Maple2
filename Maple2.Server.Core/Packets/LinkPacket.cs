using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;

namespace Maple2.Server.Core.Packets;

// The packets by which the two ends of a connection agree on what arrived (the client's CGameSocket::ProcessPacket,
// gamesocket.cpp:321). Only sent on a connection that agreed on ServerExtension.SessionResume.
public static class LinkPacket {
    // The number of the client's packets the server has seen: the client drops its copies of them, and answers with
    // the number of the server's packets it has seen (Pong).
    public static ByteWriter Ping(int received) {
        var pWriter = Packet.Of(SendOp.Ping);
        pWriter.WriteInt(received);
        return pWriter;
    }

    // After a reconnect: the number the client's count of our packets goes on from, and the last of its packets that
    // arrived. The client answers with that number (ReconnectUnk), its later packets, and its own count
    // (FinalizeReconnect).
    public static ByteWriter RetransmitRequest(int sent, int received) {
        var pWriter = Packet.Of(SendOp.FinalizeReconnect);
        pWriter.WriteInt(sent);
        pWriter.WriteInt(received);
        return pWriter;
    }
}
