using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Network;

namespace Maple2.Server.Game.PacketHandlers.Field;

// How much of one player may wait for the field's thread (FieldManager.QueuePacket), so that no player fills the memory
// or takes a whole update of the field for itself. In recorded play the most packets of one player for the field are 682
// in five seconds, 407 without the positions; a field that stood still for that long still takes them all.
//
// Past the bound a position is dropped, as over the packet budget: the next one follows with the next step. Any other
// packet waits on the player's receive thread until the field has taken some, so a purchase is still handled and
// answered. MS2_PACKET_RATE=log (PacketBudget) turns both bounds off, and the share.
public static class FieldQueueLimit {
    // The packets that may wait before a position is dropped, and before any other packet has to wait for room: all that
    // the packet budget lets through at once, so what a held line gives back passes here too.
    public static readonly int Positions = PacketBudget.Position.Burst;
    public static readonly int Packets = PacketBudget.Position.Burst + PacketBudget.Fight.Burst + PacketBudget.Clock.Burst + PacketBudget.Request.Burst;
    // The bytes that may wait. The largest packet in recorded play has 5,297.
    public const int Bytes = 4 << 20;
    // The packets of one player one update of the field handles; the rest is handled, in order, in the next ones.
    public const int PerUpdate = 256;

    // While a packet waits, the client counts as heard from this long after its last packet (chosen here, far below the
    // 90 s of HeartbeatRules).
    public const long ReceivedMarkMs = 10_000;

    // The longest a packet waits for room. A field that takes nothing for this long does not run any more.
    internal static TimeSpan RoomWait { get; set; } = TimeSpan.FromSeconds(120);

    // The bytes a waiting packet counts for: the packet's own, not the size of its rented buffer.
    public static int Size(ByteReader reader) => reader is FieldPacketReader copy ? copy.PacketLength : reader.Buffer.Length;

    public static bool HasRoom(PacketBudget.Kind kind, int packets, long bytes, int size) =>
        packets < (kind == PacketBudget.Kind.Position ? Positions : Packets) && (packets == 0 || bytes + size <= Bytes);
}

// The packets of one session that wait for a field's thread. Counted when queued and when handled or dropped.
public struct FieldQueueCount {
    private int packets;
    private long bytes;
    // The field update the share was last counted in, and its packets there (FieldQueueLimit.PerUpdate).
    private long update;
    private int handled;

    public int Packets => Volatile.Read(ref packets);
    public long Bytes => Interlocked.Read(ref bytes);

    public void Add(int size) {
        Interlocked.Increment(ref packets);
        Interlocked.Add(ref bytes, size);
    }

    public void Remove(int size) {
        Interlocked.Decrement(ref packets);
        Interlocked.Add(ref bytes, -size);
    }

    // Whether this update (a number no other update of any field has) handles one more packet of the session.
    public bool TakeShare(long of) {
        if (update != of) {
            update = of;
            handled = 0;
        }
        return ++handled <= FieldQueueLimit.PerUpdate;
    }
}
