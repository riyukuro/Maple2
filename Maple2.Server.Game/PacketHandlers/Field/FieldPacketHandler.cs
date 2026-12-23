using System.Buffers;
using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Session;
using Serilog;

namespace Maple2.Server.Game.PacketHandlers.Field;

// Safe for use for freely modifying state on Field. Handlers are run on Field's thread
public abstract class FieldPacketHandler : PacketHandler<GameSession> {
    protected FieldPacketHandler() { }

    public override bool TryHandleDeferred(GameSession session, IByteReader reader) {
        return Queue(this, session, reader, out _);
    }

    // queuedOn: the field that has the packet, null when it was dropped.
    private static bool Queue(FieldPacketHandler handler, GameSession session, IByteReader reader, out FieldManager? queuedOn) {
        queuedOn = null;
        if (reader is not ByteReader packet) {
            return false;
        }

        // Before any wait for room: what the receive thread has now is this packet's.
        (long arrived, long since) = (session.LastReceivedMs, session.ReceivedSince);
        // No field: the session has not entered one (a game session gets its field in EnterServer and keeps one
        // after). The packet is dropped; before, it ran on the receive thread with no field.
        FieldManager? field = session.Field;
        if (field is null) {
            return true;
        }

        if (!FieldQueueLimit.HasRoom(PacketBudget.KindOf(handler.OpCode), session.QueuedForField.Packets, session.QueuedForField.Bytes, packet.Length)
            && !WaitForRoom(handler, session, packet.Length, ref field)) {
            return true;
        }

        byte[] bufferCopy = ArrayPool<byte>.Shared.Rent(packet.Length);
        Array.Copy(packet.Buffer, bufferCopy, packet.Length);
        var packetCopy = new FieldPacketReader(bufferCopy, packet.Length, packet.Position) {
            ArrivedMs = arrived,
            SinceMs = since,
            Arrival = new PacketArrival(arrived, session.SilenceBefore(arrived)),
        };

        field.QueuePacket(handler, session, packetCopy);
        queuedOn = field;

        return true;
    }

    // More of the session waits for the field than may (FieldQueueLimit): false for a packet that is dropped. One that is
    // not a position waits here, on the receive thread, which reads no later packet meanwhile. field: the one the packet
    // is for, the session's new one when it moved while the packet waited.
    private static bool WaitForRoom(FieldPacketHandler handler, GameSession session, int size, ref FieldManager field) {
        PacketBudget.Kind kind = PacketBudget.KindOf(handler.OpCode);
        bool drop = kind == PacketBudget.Kind.Position;
        if (session.PacketBudget.Log.ShouldLog(DateTime.UtcNow, out int count)) {
            Log.Logger.ForContext<FieldPacketHandler>().Warning("Field queue: {Packets} packets ({Bytes} bytes) of {Session} wait for map {MapId}, {OpCode} is {Verdict:l}{LogOnly:l} (account {AccountId}, {Count} since the last line)",
                session.QueuedForField.Packets, session.QueuedForField.Bytes, session, field.MapId, $"0x{(ushort) handler.OpCode:X4}",
                drop ? "dropped" : "held back", PacketBudget.Enforce ? "" : ", log only", session.AccountId, count);
        }
        // The field's own thread is the one that makes room: it never waits here.
        if (!PacketBudget.Enforce || field.OnFieldThread) {
            return true;
        }
        if (drop) {
            return false;
        }

        // The time waited, step by step: a process that stood still (a machine asleep, a debugger) counts as one step.
        long waited = 0;
        long last = Environment.TickCount64;
        while (!FieldQueueLimit.HasRoom(kind, session.QueuedForField.Packets, session.QueuedForField.Bytes, size)) {
            if (session.Closing || session.DropsPackets) {
                return false;
            }
            // The connection is lost and the session is held, which waits for this thread. The packet is counted as
            // received, so the client does not send it again: it is taken, one over the bound.
            if (session.Held) {
                break;
            }
            if (waited > FieldQueueLimit.RoomWait.TotalMilliseconds) {
                Log.Logger.ForContext<FieldPacketHandler>().Error("Field queue: map {MapId} took no packet of {Session} in {Seconds} s, closing the session",
                    field.MapId, session, FieldQueueLimit.RoomWait.TotalSeconds);
                session.Cut();
                return false;
            }
            Thread.Sleep(10);
            long now = Environment.TickCount64;
            waited += Math.Min(now - last, 1000);
            last = now;
            // The client is there: its packet is this one, so a long wait here is not its silence (HeartbeatRules).
            if (now - session.LastReceivedMs >= FieldQueueLimit.ReceivedMarkMs) {
                session.MarkReceived(now);
            }
        }
        field = session.Field ?? field;
        return true;
    }

    // The longest a receive thread waits for a queued move (QueueAndWait): past the save's longest wait on a reset
    // being stored (60 s) and the World calls' deadlines.
    internal static readonly TimeSpan MoveWait = TimeSpan.FromSeconds(120);

    // For a move that saves the session (the channel change, the quit to the character select): queued on the field
    // thread, and the session's receive thread reads no later packet until the field thread has handled it, as when
    // the handler ran on the receive thread. A packet read meanwhile by a handler that runs on the receive thread (a
    // guild fund donation) would else run during or after the move's save, and what it changed is not saved. The wait
    // ends early once the move's save is made (the session's later packets are then dropped, PacketRouter) or the
    // session closes: a Disconnect of the handler joins the receive thread. It also ends when the field it was queued
    // on is disposed (a room whose time ran out) or the session is no longer in it before the packet started: that
    // field never runs it. Once it started, the wait lasts until it is done: a portal, ReturnField or EnterInitField
    // sets the new field in the middle of the handler, while the player is still being moved over.
    protected bool QueueAndWait(GameSession session, IByteReader reader) {
        var awaited = new AwaitedPacket(this);
        if (!Queue(awaited, session, reader, out FieldManager? field)) {
            return false;
        }
        if (field == null) {
            return true;
        }
        long end = Environment.TickCount64 + (long) MoveWait.TotalMilliseconds;
        while (!awaited.Done.Wait(20)) {
            if (session.State is SessionState.Disconnected || session.DropsPackets) {
                break;
            }
            // The field is read before Started: a field the packet itself changed is seen with Started set.
            if ((field.Disposed || session.Field != field) && !awaited.Started) {
                break;
            }
            if (Environment.TickCount64 > end) {
                Logger.Warning("{Handler} of {Session}: not handled on the field thread after {Seconds} s, reading on", GetType().Name, session, MoveWait.TotalSeconds);
                break;
            }
        }
        return true;
    }

    // The queued packet of QueueAndWait: handled by its handler, then marks the wait done.
    private sealed class AwaitedPacket : FieldPacketHandler {
        private readonly FieldPacketHandler inner;
        public readonly ManualResetEventSlim Done = new();
        // Set once the field thread began the packet (QueueAndWait then waits for Done whatever the field is).
        private volatile bool started;
        public bool Started => started;

        public AwaitedPacket(FieldPacketHandler inner) {
            this.inner = inner;
        }

        public override RecvOp OpCode => inner.OpCode;

        public override void Handle(GameSession session, IByteReader packet) {
            started = true;
            try {
                inner.Handle(session, packet);
            } finally {
                Done.Set();
            }
        }
    }
}
