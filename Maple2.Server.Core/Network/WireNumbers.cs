using System.Buffers.Binary;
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

    public static ushort ToGms2(SendOp op) {
        var number = (ushort) op;
        if (number >= OWN) return number;
        if (number > LAST_SHARED_SEND || op is SendOp.DpsStat) return NONE;
        return (ushort) (number + (number >= 0x60 ? 2 : number >= 0x2E ? 1 : 0));
    }

    public static RecvOp FromGms2(ushort number) {
        if (number >= OWN) return (RecvOp) number;
        // 0x38 and 0xAC are the two numbers only the global client sends.
        if (number is 0x38 or 0xAC) return (RecvOp) NONE;
        return (RecvOp) (number - (number > 0xAC ? 2 : number > 0x38 ? 1 : 0));
    }

    // The packet with the global client's number, as a copy: the same bytes may wait for a resumed connection. Null for a
    // packet that client does not know.
    public static byte[]? ForGms2(byte[] packet) {
        ushort number = ToGms2((SendOp) BinaryPrimitives.ReadUInt16LittleEndian(packet));
        if (number == NONE) return null;

        var copy = (byte[]) packet.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(copy, number);
        return copy;
    }

    // In place: the buffer is this connection's own.
    public static void ReadGms2(byte[] packet, int length) {
        if (length < sizeof(ushort)) return;
        RecvOp op = FromGms2(BinaryPrimitives.ReadUInt16LittleEndian(packet));
        BinaryPrimitives.WriteUInt16LittleEndian(packet, (ushort) op);
    }
}
