using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Tools;

namespace Maple2.Server.Game.Packets;

public static class EmotePacket {
    private enum Command : byte {
        Load = 0,
        Learn = 1,
        Error = 3,
    }

    public static ByteWriter Load(IList<Emote> emotes) {
        var pWriter = Packet.Of(SendOp.Emote);
        pWriter.WriteByte((byte) Command.Load);
        pWriter.WriteInt(emotes.Count);
        foreach (Emote emote in emotes) {
            pWriter.WriteInt(emote.Id);
            pWriter.WriteInt(emote.Level);
            if (ClientVersion.IsGms2) {
                pWriter.WriteLong(emote.ExpiryTime); // all the global client keeps: no favourites, no learn time
                continue;
            }
            pWriter.WriteBool(emote.Permanent);
            pWriter.WriteLong(emote.ExpiryTime);
            pWriter.WriteLong(emote.LearnTime);
            pWriter.WriteBool(emote.Favorite);
        }

        return pWriter;
    }

    public static ByteWriter Learn(Emote emote) {
        var pWriter = Packet.Of(SendOp.Emote);
        pWriter.WriteByte((byte) Command.Learn);
        pWriter.WriteInt(emote.Id);
        pWriter.WriteInt(emote.Level);
        pWriter.WriteLong(emote.ExpiryTime);
        if (!ClientVersion.IsGms2) {
            pWriter.WriteLong(emote.LearnTime);
        }

        return pWriter;
    }

    public static ByteWriter Error(EmoteError error) {
        var pWriter = Packet.Of(SendOp.Emote);
        pWriter.WriteByte((byte) Command.Error);
        pWriter.WriteByte((byte) error);

        return pWriter;
    }
}
