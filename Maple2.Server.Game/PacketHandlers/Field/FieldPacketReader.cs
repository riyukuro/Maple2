using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Network;

namespace Maple2.Server.Game.PacketHandlers.Field;

// The copy of a packet that waits for the field thread. Its buffer is rented and can be longer than the packet,
// so Length and Available count the rented size; PacketLength is the size of the packet itself.
public sealed class FieldPacketReader : ByteReader {
    public int PacketLength { get; }
    // When the packet arrived; it is handled later, on the field's thread.
    public PacketArrival? Arrival { get; init; }

    // When the packet came (Environment.TickCount64, FieldManager.FieldTick's time), and the earliest time it can have been
    // made at (Session.ReceivedSince). The field may handle it later, with others that came after it.
    public long ArrivedMs { get; init; } = Environment.TickCount64;
    public long SinceMs { get; init; } = Environment.TickCount64;

    public FieldPacketReader(byte[] buffer, int packetLength, int offset) : base(buffer, offset) {
        PacketLength = packetLength;
    }
}

// The server's time (Environment.TickCount64, as the field tick) a packet arrived at, and how long the client was
// silent just before (Session.SilenceBefore).
public readonly record struct PacketArrival(long Tick, long SilenceMs);

public static class PacketReaderExtensions {
    // When the packet came and the earliest time it can have been made at; now for one that did not wait for the field.
    public static (long Arrived, long Since) Times(this IByteReader packet, long now) {
        if (packet is BoundedPacketReader bounded) {
            packet = bounded.Inner;
        }
        return packet is FieldPacketReader field ? (field.ArrivedMs, field.SinceMs) : (now, now);
    }

    // Bytes of the packet that are not read yet.
    public static int Remaining(this IByteReader packet) {
        return packet is FieldPacketReader field ? field.PacketLength - field.Position : packet.Available;
    }
}
