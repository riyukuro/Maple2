using Maple2.PacketLib.Tools;

namespace Maple2.Server.Game.PacketHandlers.Field;

// The copy of a packet that waits for the field thread. Its buffer is rented and can be longer than the packet,
// so Length and Available count the rented size; PacketLength is the size of the packet itself.
public sealed class FieldPacketReader : ByteReader {
    public int PacketLength { get; }
    // When the packet arrived; it is handled later, on the field's thread.
    public PacketArrival? Arrival { get; init; }

    public FieldPacketReader(byte[] buffer, int packetLength, int offset) : base(buffer, offset) {
        PacketLength = packetLength;
    }
}

// The server's time (Environment.TickCount64, as the field tick) a packet arrived at, and how long the client was
// silent just before (Session.SilenceBefore).
public readonly record struct PacketArrival(long Tick, long SilenceMs);

public static class PacketReaderExtensions {
    // Bytes of the packet that are not read yet.
    public static int Remaining(this IByteReader packet) {
        return packet is FieldPacketReader field ? field.PacketLength - field.Position : packet.Available;
    }
}
