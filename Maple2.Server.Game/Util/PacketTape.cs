using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;

namespace Maple2.Server.Game.Util;

// A GM test hook for the abuse checks (DebugCommand "flood"): the packets a burst hands to the session's packet
// router as if the client had sent them, so a check is proven on the server's own path with the client's own
// packets. The tape keeps the last packet the client sent of each op code; it is off until a GM turns it on, so a
// normal session keeps nothing.
public sealed class PacketTape {
    private readonly object mutex = new();
    private readonly Dictionary<RecvOp, (byte[] Packet, long At)> last = new();
    // A held tape keeps what it has and records nothing more ("flood tape hold"): the position sync it kept is then
    // where the player stood at the hold, however far the player walks after it.
    public volatile bool Held;

    // Keeps a copy of one received packet (op code first). A chat command line is not kept, so the line typed before
    // it is the one a "flood replay UserChat" sends again. Of the skill packets only a cast (mode 0) is kept: the
    // attack and sync packets that follow it would otherwise be the last one, and a replay would cast nothing.
    public void Record(byte[] buffer, int length, long now) {
        if (Held || length < 2 || buffer.Length < length) {
            return;
        }
        var op = (RecvOp) (buffer[0] | buffer[1] << 8);
        if (op == RecvOp.UserChat && IsCommandLine(buffer, length) || op == RecvOp.Skill && (length < 3 || buffer[2] != 0)) {
            return;
        }
        byte[] copy = buffer.AsSpan(0, length).ToArray();
        lock (mutex) {
            last[op] = (copy, now);
        }
    }

    public (byte[] Packet, long At)? Last(RecvOp op) {
        lock (mutex) {
            return last.TryGetValue(op, out (byte[] Packet, long At) entry) ? entry : null;
        }
    }

    // A UserChat packet (op, i32 type, text as u16 length and UTF-16) whose text starts with '/' and is not a whisper or
    // club line: the chat handler runs it as a command (UserChatHandler).
    internal static bool IsCommandLine(byte[] buffer, int length) {
        if (length < 10) {
            return false;
        }
        var type = (ChatType) BitConverter.ToInt32(buffer, 2);
        return type != ChatType.WhisperTo && type != ChatType.Club && BitConverter.ToUInt16(buffer, 6) > 0 && buffer[8] == '/' && buffer[9] == 0;
    }

    // The bytes the index-th replay (0 first) of a recorded packet sends at now. A skill cast (Skill mode 0: i64 cast
    // id, i32 cast tick) gets a cast id of its own and its tick moved on by the time since it was recorded, as the client
    // writes a new cast; any other packet is sent as recorded (a position sync then lies where the player was).
    public static byte[] ForReplay(byte[] packet, long recordedAt, long now, int index) {
        byte[] copy = (byte[]) packet.Clone();
        if (copy.Length >= 15 && (RecvOp) (copy[0] | copy[1] << 8) == RecvOp.Skill && copy[2] == 0) {
            long castId = BitConverter.ToInt64(copy, 3);
            BitConverter.TryWriteBytes(copy.AsSpan(3), unchecked(castId + ReplayCastIdStep * (index + 1)));
            int castTick = BitConverter.ToInt32(copy, 11);
            BitConverter.TryWriteBytes(copy.AsSpan(11), unchecked(castTick + (int) Math.Clamp(now - recordedAt, 0, int.MaxValue)));
        }
        return copy;
    }

    public const long ReplayCastIdStep = 1_000_003;

    // A chat line as the client writes it (UserChatHandler: i32 type, text, recipient, i64 club id).
    public static byte[] ChatLine(ChatType type, string message, string recipient = "") {
        var writer = new ByteWriter();
        writer.Write<RecvOp>(RecvOp.UserChat);
        writer.Write<ChatType>(type);
        writer.WriteUnicodeString(message);
        writer.WriteUnicodeString(recipient);
        writer.WriteLong(0);
        return writer.ToArray();
    }

    // A trade request to a character (Trade mode 0, i64 character id) and the asked player's decline of it (mode 4,
    // i64 the requester's character id).
    public static byte[] TradeRequest(long characterId) {
        var writer = new ByteWriter();
        writer.Write<RecvOp>(RecvOp.Trade);
        writer.WriteByte(0);
        writer.WriteLong(characterId);
        return writer.ToArray();
    }

    public static byte[] TradeDecline(long requesterId) {
        var writer = new ByteWriter();
        writer.Write<RecvOp>(RecvOp.Trade);
        writer.WriteByte(4);
        writer.WriteLong(requesterId);
        return writer.ToArray();
    }
}
