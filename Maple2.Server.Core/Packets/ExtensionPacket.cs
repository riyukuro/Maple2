using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.World.Service;

namespace Maple2.Server.Core.Packets;

// The commands of the extension opcode (Network/ServerExtensions.cs): the byte after the op. Sent only on a connection
// that agreed on the command's extension; the original client never gets one.
public enum ExtensionCommand : byte {
    // Client: no body, asks for the load of each channel. Server: u16 count, then per channel i16 channel, u8 load %.
    ChannelLoad = 1,
    // Server only, on a login connection with WebLogin, right before RequestLogin: unicode string, the HTTPS address
    // of the ticket endpoint.
    WebLogin = 2,
}

public static class ExtensionPacket {
    public static ByteWriter WebLogin(string url) {
        var pWriter = Packet.Of(SendOp.Extension, 5 + url.Length * 2);
        pWriter.Write<ExtensionCommand>(ExtensionCommand.WebLogin);
        pWriter.WriteUnicodeString(url);
        return pWriter;
    }

    // The load of each listed channel: its characters over Target.ChannelCapacity, 0 to 100. Null when the World
    // sent no count per channel (a World older than the counts): nothing is sent then and the lists stay as they are.
    public static ByteWriter? ChannelLoad(ChannelsResponse response, int capacity) {
        if (response.ChannelOnline.Count != response.Channels.Count) {
            return null;
        }
        var pWriter = Packet.Of(SendOp.Extension, 5 + response.Channels.Count * 3);
        pWriter.Write<ExtensionCommand>(ExtensionCommand.ChannelLoad);
        pWriter.Write<ushort>((ushort) response.Channels.Count);
        for (int i = 0; i < response.Channels.Count; i++) {
            pWriter.WriteShort((short) response.Channels[i]);
            pWriter.WriteByte((byte) ServerListPacket.TrafficPercent(response.ChannelOnline[i], 1, capacity));
        }
        return pWriter;
    }
}
