using System.Buffers.Binary;
using System.Collections.Concurrent;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;

namespace Maple2.Server.Core.Network;

// SendOp and RecvOp hold the Korean client's packet numbers. The global client (version 12) has the same packets in the
// same order with three added on the way, so its number is the Korean one plus 0, 1 or 2. The server works with the
// Korean numbers throughout; a packet's number is changed where it leaves for the client and where it comes in.
public static class WireNumbers {
    // The global client's reader ends here (WaterGunSkill); what comes later is not sent to it, nor is DpsStat.
    private const ushort LAST_SHARED_SEND = 0x12F;
    // The own packets of this server and our client.
    private const ushort OWN = 0x7E00;
    public const ushort NONE = 0xFFFF;
    // The first number the global client never sends.
    private const ushort RECV_END = 0xC0;
    // Added to a number no packet of this server stands for, so the log names it and no handler takes it: the result is
    // behind every number of a packet, the own ones too.
    private const ushort FOREIGN = 0x8000;

    public static ushort ToGms2(SendOp op) {
        var number = (ushort) op;
        if (number >= OWN) return number;
        if (number > LAST_SHARED_SEND || op is SendOp.DpsStat) return NONE;
        return (ushort) (number + (number >= 0x60 ? 2 : number >= 0x2E ? 1 : 0));
    }

    // The packet of a number the global client names in its error log. A number only its own server sends stays as it is.
    public static SendOp SentAs(ushort number) =>
        number is >= OWN or 0x2E or 0x61 ? (SendOp) number : (SendOp) (number - (number > 0x61 ? 2 : number > 0x2E ? 1 : 0));

    public static RecvOp FromGms2(ushort number) {
        if (number >= OWN) return (RecvOp) number;
        // The Korean client has no Maple Survival; its packet got a number behind the others here.
        if (number == 0xAC) return RecvOp.MapleSurvival;
        // 0x38 is the other number only the global client sends. What follows its last number would come out as a
        // packet only the Korean client has.
        if (number is 0x38 or >= RECV_END) return (RecvOp) (number | FOREIGN);
        return (RecvOp) (number - (number > 0xAC ? 2 : number > 0x38 ? 1 : 0));
    }

    // In place of a packet, or a mode of one, that the global client lacks: it gets no further than Session.Send. A
    // packet class returns it instead of its bytes, as only it knows which client a mode's number is from.
    public static ByteWriter Lacks(SendOp op, byte mode) {
        var packet = new ByteWriter(5);
        packet.Write<ushort>(NONE);
        packet.Write<SendOp>(op);
        packet.WriteByte(mode);
        return packet;
    }

    // The names of the packets that were not sent, made once: some would go out with every hit. The key is the packet's
    // number, with its mode and MODE where only that is lacking.
    private static readonly ConcurrentDictionary<int, string> LackedNames = new();
    private const int MODE = 1 << 24;

    private static string LackedName(int key) {
        return LackedNames.GetOrAdd(key, static k => (k & MODE) == 0 ? ((SendOp) k).ToString() : $"{(SendOp) k} mode {(byte) (k >> 16)}");
    }

    // False for a packet the global client lacks, with its name for the log.
    public static bool HasGms2(ReadOnlySpan<byte> packet, out string name) {
        name = string.Empty;
        if (packet.Length < sizeof(ushort)) {
            name = "a packet without a number";
            return false;
        }
        ushort number = BinaryPrimitives.ReadUInt16LittleEndian(packet);
        if (number == NONE) {
            name = packet.Length < 5 ? "a packet without a number" : LackedName(MODE | packet[4] << 16 | BinaryPrimitives.ReadUInt16LittleEndian(packet[2..]));
            return false;
        }
        if (ToGms2((SendOp) number) == NONE) {
            name = LackedName(number);
            return false;
        }
        if (packet.Length > sizeof(ushort) && LacksMode((SendOp) number, packet[sizeof(ushort)])) {
            name = LackedName(MODE | packet[sizeof(ushort)] << 16 | number);
            return false;
        }
        return true;
    }

    // The packet with the global client's number, as a copy: the same bytes may wait for a resumed connection. Null for a
    // packet that client does not know.
    public static byte[]? ForGms2(byte[] packet) {
        ushort number = ToGms2((SendOp) BinaryPrimitives.ReadUInt16LittleEndian(packet));
        if (number == NONE) return null;

        var copy = (byte[]) packet.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(copy, number);
        if (copy.Length > sizeof(ushort)) {
            copy[sizeof(ushort)] = ModeToGms2((SendOp) BinaryPrimitives.ReadUInt16LittleEndian(packet), copy[sizeof(ushort)]);
        }
        return copy;
    }

    // The modes the numbering below leaves out: sent on, each would arrive as the message that has its number there.
    private static bool LacksMode(SendOp op, byte mode) => op switch {
        SendOp.Guild => mode is 49 or 52 or 98,
        SendOp.Party => mode is 54,
        SendOp.HideAndSeek => mode is 1,
        _ => false,
    };

    // Guild, Party and HideAndSeek answers are numbered on without the modes only the Korean client has: 49, 52 (the event
    // fund) and 98 of Guild (140a91fd0), 54 of Party (140b86ae0), 1 (the map props to hide) of HideAndSeek. The other
    // packets' modes are the same or differ in their packet class.
    private static byte ModeToGms2(SendOp op, byte mode) => op switch {
        SendOp.Guild => (byte) (mode - (mode > 98 ? 3 : mode > 52 ? 2 : mode > 49 ? 1 : 0)),
        SendOp.Party => (byte) (mode - (mode > 54 ? 1 : 0)),
        SendOp.HideAndSeek => (byte) (mode - (mode > 1 ? 1 : 0)),
        _ => mode,
    };

    // Guild requests are numbered as the answers are. What follows the last one stays behind every mode here.
    private static byte GuildModeFromGms2(byte mode) =>
        (byte) Math.Min(mode + (mode > 95 ? 3 : mode > 50 ? 2 : mode > 48 ? 1 : 0), byte.MaxValue);

    // In place: the buffer is this connection's own.
    public static void ReadGms2(byte[] packet, int length) {
        if (length < sizeof(ushort)) return;
        RecvOp op = FromGms2(BinaryPrimitives.ReadUInt16LittleEndian(packet));
        BinaryPrimitives.WriteUInt16LittleEndian(packet, (ushort) op);
        if (op is RecvOp.Guild && length > sizeof(ushort)) {
            packet[sizeof(ushort)] = GuildModeFromGms2(packet[sizeof(ushort)]);
        }
    }
}
