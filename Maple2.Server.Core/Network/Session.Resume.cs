using System.Buffers.Binary;
using System.Net.Sockets;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;

namespace Maple2.Server.Core.Network;

// A session that outlives its connection (extension SessionResume). While its client agreed on it, the session keeps
// what it sent until the client confirms it (ResumeWindow). When the connection is lost the session is held: it stays
// where it is, takes no packets and sends none. A new connection of the client that proves it is the same one takes
// the session over (Resume): that connection, itself a session without a character, only carries the packets then.
//
// Locks, in this order: holdGate, packetGate, InlineGate, the window. The packets of a resumable session are counted and
// handled under its packetGate, so none is handled beside a loss or a resume. Not under its InlineGate: the receive
// thread waits there for a move that the field's thread runs, and that move's save takes the InlineGate.
public abstract partial class Session {
    // The packets kept for one session (chosen here). Connected, the client confirms at least every PING_BYTES, so
    // only a slow connection has more than a few hundred KB waiting. Held, a session over it ends.
    public const int RESUME_WINDOW_BYTES = 2 * 1024 * 1024;
    // Of all sessions together, and what each may keep past that (chosen here): a client is asked to confirm at least
    // that often.
    public const long RESUME_TOTAL_BYTES = 256L * 1024 * 1024;
    private static readonly ResumeBudget Budget = new(RESUME_TOTAL_BYTES, PING_BYTES);
    // The client is asked to confirm after this much, or with the first packet after this time.
    private const int PING_BYTES = 64 * 1024;
    private const long PING_MS = 5000;
    // How often a held session's scheduler runs: a connected one's runs with the client's packets.
    private const int HOLD_LOOP_MS = 100;
    private static readonly TimeSpan ResumeWait = TimeSpan.FromSeconds(5);

    private volatile ResumeWindow? window;
    // The client's count of our packets was not ours: the session goes on, but its next loss ends it.
    private volatile bool windowOff;
    private volatile bool held;
    private bool holdOver;
    private long holdEndMs;
    private Timer? holdTimer;
    private volatile Session? carrier; // the connection that carries this session, null for its own
    private volatile Session? served; // on a carrier: the session it carries
    private int received; // the client's packets seen, as the client numbers them
    private bool waitsForAck; // resumed, the client has not answered yet
    private bool waitsForEnd; // it sends what we missed
    private readonly Queue<int> pings = new();
    private long pingMs;
    private int pingBytes;
    private long sentMs;
    private int ended;
    private object? holdGate;
    private object HoldGate => LazyInitializer.EnsureInitialized(ref holdGate);

    private object? packetGate;
    private object PacketGate => LazyInitializer.EnsureInitialized(ref packetGate);

    private Session Link => carrier ?? this;

    /// <summary>The client said that it closes the connection on purpose: its end is not a loss.</summary>
    public volatile bool Leaves;

    /// <summary>The connection is lost and the session waits for its client.</summary>
    public bool Held => held;

    /// <summary>The bytes kept for a resume.</summary>
    public int KeptBytes {
        get {
            if (window is not { } sent) {
                return 0;
            }
            lock (sent) {
                return sent.Bytes;
            }
        }
    }

    /// <summary>This connection carries a session that was resumed on it.</summary>
    protected bool Carries => served != null;

    /// <summary>The time a lost session is held; zero for a session that is never held.</summary>
    protected virtual TimeSpan HoldTime => TimeSpan.Zero;

    /// <summary>Whether a loss right now may hold the session.</summary>
    protected virtual bool Holdable => false;

    /// <summary>The connection was lost: the session is held from now on. No packet of the client is handled meanwhile.</summary>
    protected virtual void OnHeld() { }

    /// <summary>The session goes on, on a new connection.</summary>
    protected virtual void OnResumed() { }

    /// <summary>The client's public key for a resume (ResumeProof).</summary>
    public virtual void OnResumeKey(ReadOnlySpan<byte> key) { }

    /// <summary>The numbers of this connection's hello, drawn for it alone: what the client sends with and receives with.</summary>
    protected (uint Riv, uint Siv) HelloNumbers => (riv, siv);

    // The client counts from ResponseKey on, both ways.
    private void StartWindow() {
        if (window == null && served == null && HoldTime > TimeSpan.Zero && Extensions.Has(ServerExtension.SessionResume)) {
            pingMs = Environment.TickCount64;
            Volatile.Write(ref sentMs, pingMs);
            window = new ResumeWindow(RESUME_WINDOW_BYTES, Budget);
        }
    }

    // One decrypted packet of this connection.
    private void Receive(PoolByteReader packet) {
        Session target = served ?? this;
        // A session that closes handles nothing more. A close by a handler on the field's thread also waits for this thread,
        // which would wait for that field with the next packet.
        if (target.Closing) {
            return;
        }
        if (target.window == null) {
            if (OpOf(packet.Buffer, packet.Available) == (ushort) RecvOp.ResponseKey) {
                target.StartWindow();
            }
            target.Handle(packet);
            return;
        }

        bool broken = false;
        lock (target.PacketGate) {
            switch (target.Take(this, packet.Buffer.AsSpan(0, packet.Available))) {
                case Taken.Handle:
                    target.Handle(packet);
                    break;
                case Taken.Broken:
                    broken = true;
                    break;
            }
        }
        if (broken) {
            Logger.Warning("Closing {Session}: its client's resume does not fit what it was asked for", target);
            target.Cut();
        }
    }

    private void Handle(PoolByteReader packet) {
        MarkPacket(Environment.TickCount64);
#if DEBUG
        LogRecv(packet.Buffer);
#endif
        OnReceived(packet.Buffer, packet.Available);
        OnPacket?.Invoke(this, packet);
    }

    private enum Taken { Handle, Drop, Broken }

    // Counts a packet as the client numbers it and takes the ones that belong to the connection. A packet dropped here
    // is not counted, so the client sends it again on its next connection. Under PacketGate.
    private Taken Take(Session from, ReadOnlySpan<byte> packet) {
        if (held || Link != from || packet.Length < 2) {
            return Taken.Drop;
        }

        var op = (RecvOp) OpOf(packet, packet.Length);
        int value = packet.Length >= 6 ? BinaryPrimitives.ReadInt32LittleEndian(packet[2..]) : -1;
        if (waitsForAck) {
            // Whatever comes before the answer was written before the client knew that the session goes on.
            if (op != RecvOp.ReconnectUnk) {
                return Taken.Drop;
            }
            if (value != received) {
                return Taken.Broken;
            }
            waitsForAck = false;
            waitsForEnd = true;
            return Taken.Drop;
        }
        if (waitsForEnd && op == RecvOp.FinalizeReconnect) {
            if (value < received) {
                return Taken.Broken;
            }
            received = value;
            waitsForEnd = false;
            return Taken.Drop;
        }

        received++;
        if (op != RecvOp.Pong) {
            return Taken.Handle;
        }
        MarkReceived(Environment.TickCount64);
        Confirm(value);
        return Taken.Drop;
    }

    // The client's answer to the oldest Ping: its count of our packets, that Ping included.
    private void Confirm(int count) {
        ResumeWindow sent = window!;
        lock (sent) {
            if (windowOff) {
                return;
            }
            if (pings.TryDequeue(out int number) && number == count) {
                sent.Ack(count);
                return;
            }
            windowOff = true;
            sent.Ack(sent.Last);
        }
        Logger.Warning("{Session} cannot be resumed: its client counts {Count} packets, not {Number}", this, count, sent.Last);
    }

    // Queues a packet of a resumable session. The number it gets is its place in the queue, so both happen in one lock.
    private bool SendNumbered(ResumeWindow sent, byte[] packet) {
        lock (sent) {
            if (held) {
                if (holdOver || OfConnection(packet)) {
                    return true;
                }
                if (!sent.Add(packet, NewestKey(packet))) {
                    holdOver = true;
                    Logger.Information("Ending the hold of {Session}: {Bytes} bytes wait for its client, {Total} for all", this, sent.Bytes, Budget.Bytes);
                    // Not here: the sender is a field's thread, and the close saves.
                    ThreadPool.QueueUserWorkItem(_ => Cut(nameof(SendNumbered)));
                }
                return true;
            }

            if (!windowOff) {
                sent.Add(packet);
            }
            if (!Link.Enqueue(packet)) {
                return false;
            }
            pingBytes += packet.Length;
            long now = Environment.TickCount64;
            Volatile.Write(ref sentMs, now);
            if (!windowOff && (pingBytes >= PING_BYTES || now - pingMs >= PING_MS)) {
                pingBytes = 0;
                pingMs = now;
                byte[] ping = LinkPacket.Ping(Volatile.Read(ref received)).ToArray();
                sent.Add(ping);
                pings.Enqueue(sent.Last);
                Link.Enqueue(ping);
            }
            return true;
        }
    }

    /// <summary>
    /// Sends a packet to a client that got none for this long: one that may resume takes silence for a lost connection.
    /// Not for the session's thread, which runs with the client's packets and waits for its handlers.
    /// </summary>
    public void KeepAlive(TimeSpan quiet, Func<ByteWriter> packet) {
        if (window != null && !held && Environment.TickCount64 - Volatile.Read(ref sentMs) >= (long) quiet.TotalMilliseconds) {
            Send(packet());
        }
    }

    private bool Enqueue(byte[] packet) {
        StartSendWorker();
        try {
            long waiting = Interlocked.Add(ref waitingBytes, packet.Length);
            sendQueue.Add((packet, packet.Length));
            if (sendSignal != null) {
                SendHold.Queued(sendSignal);
            }
            if (waiting > MAX_WAITING_BYTES && Interlocked.Exchange(ref overfull, 1) == 0) {
                Session target = served ?? this;
                Logger.Warning("Closing {Session}: {Bytes} bytes wait for its client", target, waiting);
                // Not here: the sender is a field's thread, and the close saves.
                ThreadPool.QueueUserWorkItem(_ => target.Cut(nameof(Enqueue)));
            }
            return true;
        } catch (InvalidOperationException) {
            // Queue was completed/disposed
            Logger.Debug("SendQueue add failed - queue completed");
            return false;
        }
    }

    // Packets that say something about the connection or the moment they were sent in: nothing to a later connection.
    private static bool OfConnection(byte[] packet) {
        return (SendOp) OpOf(packet, packet.Length) switch {
            SendOp.Ping or SendOp.Reconnect or SendOp.RequestHeartbeat => true,
            // An answer (0) that comes late sets the client's clock back; the next request (2) is a second away.
            SendOp.ResponseTimeSync => packet.Length > 2 && packet[2] is (0 or 2),
            // The early copy of a movement whose UserSync or RideSync follows.
            SendOp.Extension => packet.Length > 2 && (packet[2] == (byte) ExtensionCommand.RemoteMotion || ServerBlockPacket.OfTheMoment(packet)),
            _ => false,
        };
    }

    // The states of which only the newest counts for a client that saw none of them: where a player or an npc is.
    private static long NewestKey(byte[] packet) {
        ushort op = OpOf(packet, packet.Length);
        int at = (SendOp) op switch {
            SendOp.UserSync or SendOp.RideSync => 2,
            SendOp.NpcControl when packet.Length > 3 && BinaryPrimitives.ReadInt16LittleEndian(packet.AsSpan(2)) == 1 => 6,
            _ => 0,
        };
        return at == 0 || packet.Length < at + 4 ? 0 : (long) op << 32 | BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(at));
    }

    private static ushort OpOf(ReadOnlySpan<byte> packet, int length) {
        return length < 2 ? (ushort) 0 : BinaryPrimitives.ReadUInt16LittleEndian(packet);
    }

    // This connection's packets have ended. Lost: the client did not close it in a way that says why, and neither did
    // we; otherwise something was wrong with what it sent.
    private void LinkEnded(bool lost) {
        Session target = served ?? this;
        if (lost && target.window != null) {
            target.LinkLost(this);
        } else if (target.window == null || !target.held && target.Link == this) {
            target.Cut();
        }
        if (target != this) {
            Cut();
        }
    }

    private void LinkLost(Session from) {
        // A close ends its connection from a thread that may be in a handler, and a resume that waits for that handler
        // has the HoldGate: not waited for.
        if (Closing) {
            from.CloseLink();
            return;
        }
        bool cut;
        lock (HoldGate) {
            if (Closing || held || Link != from) {
                from.CloseLink();
                return;
            }
            cut = !Hold(from);
        }
        if (cut) {
            Cut();
        }
    }

    /// <summary>The session closes or has closed: nothing more of its client is handled.</summary>
    public bool Closing => disposed || Volatile.Read(ref disconnecting) == 1;

    // Begins the hold; false when the session may not be held and has to close. Under HoldGate.
    private bool Hold(Session from) {
        TimeSpan time = HoldTime;
        if (window is not { } sent || windowOff || time <= TimeSpan.Zero || Leaves || !Holdable) {
            return false;
        }
        // The connection's place is free from now on, so held sessions have a count of their own.
        if (Limits?.Hold(this, from.RemoteAddress) == false) {
            Logger.Information("{Session} is not held: too many are", this);
            return false;
        }
        if (disposed) { // its Dispose may have been past EndResume
            Limits?.EndHold(this);
            return false;
        }

        lock (sent) {
            sent.BeginHold();
            held = true;
        }
        from.CloseLink();
        Logger.Information("Holding {Session} for {Seconds} s: its connection is lost", this, (int) time.TotalSeconds);

        // A handler that still runs ends first; none starts while held.
        if (!Monitor.TryEnter(PacketGate, ResumeWait)) {
            Logger.Warning("{Session} is not held: a handler still runs", this);
            return false;
        }
        try {
            lock (InlineGate) { // a close and a move's save wait for it, as for a handler
                // By that handler: the close saves. Or a move that began since the first look, on the field's thread: its
                // save is being written, and one made here would end it and send the move from this thread.
                if (Closing || Leaves || !Holdable) {
                    return false;
                }
                OnHeld();
            }
        } catch (Exception ex) {
            Logger.Error(ex, "{Session} is not held", this);
            return false;
        } finally {
            Monitor.Exit(PacketGate);
        }

        Interlocked.Exchange(ref holdEndMs, Environment.TickCount64 + (long) time.TotalMilliseconds);
        holdTimer?.Dispose();
        holdTimer = new Timer(_ => HoldTick(), null, HOLD_LOOP_MS, HOLD_LOOP_MS);
        if (disposed) {
            holdTimer.Dispose();
        }
        return true;
    }

    private void HoldTick() {
        if (!held || Closing) {
            return;
        }
        if (Environment.TickCount64 < Interlocked.Read(ref holdEndMs)) {
            pipeScheduler?.Schedule(static _ => { }, null); // wakes the session's thread for one round of RunLoop
            return;
        }

        // A resume that runs right now decides first.
        if (!Monitor.TryEnter(HoldGate)) {
            return;
        }
        try {
            if (!held || Closing) {
                return;
            }
            holdOver = true;
        } finally {
            Monitor.Exit(HoldGate);
        }
        Logger.Information("The hold of {Session} is over: its client did not come back", this);
        Cut();
    }

    // The session's thread, after each round of packets.
    private void RunLoop() {
        Session target = served ?? this;
        if (target.window == null) {
            target.OnLoop?.Invoke();
            return;
        }
        lock (target.PacketGate) {
            if (target.held ? target == this : target.Link == this) {
                target.OnLoop?.Invoke();
            }
        }
    }

    /// <summary>
    /// Lets this session go on with the client of a new connection, which only carries it from then on. The caller
    /// has made sure that the client is the session's own. A session whose connection has not ended is taken off it
    /// first: the client that is back has lost it, whether or not the server saw that yet.
    /// </summary>
    /// <param name="by">The new connection; runs on its receiving thread.</param>
    /// <param name="sequence">The number of the last packet the client got.</param>
    /// <param name="result">Tells the client that its session goes on; the packets it missed follow.</param>
    /// <returns>False when the session cannot go on there; the new connection is as it was.</returns>
    protected bool Resume(Session by, int sequence, byte[] result) {
        if (by == this || by.window != null || by.served != null || !Monitor.TryEnter(HoldGate, ResumeWait)) {
            return false;
        }
        int again, bytes;
        try {
            if (Closing || window is not { } sent || windowOff) {
                return false;
            }
            if (!held) {
                Session old = Link;
                if (Leaves || !Holdable) {
                    return false;
                }
                Logger.Information("{Session} is resumed from {New} while its connection from {Old} was still open: the old one is closed",
                    this, by.name, old.name);
                if (!Hold(old)) {
                    ThreadPool.QueueUserWorkItem(_ => Cut(nameof(Resume)));
                    return false;
                }
            }
            if (!Monitor.TryEnter(PacketGate, ResumeWait)) {
                return false;
            }
            try {
                if (Closing) {
                    return false;
                }
                lock (sent) {
                    if (holdOver) {
                        return false;
                    }
                    IReadOnlyList<byte[]>? missed = sent.Replay(sequence, result, OfConnection);
                    if (missed == null) {
                        return false;
                    }

                    pings.Clear();
                    pingBytes = 0;
                    pingMs = Environment.TickCount64;
                    waitsForAck = true;
                    waitsForEnd = false;
                    // Before anything is sent: the client's answer is this session's from the first packet on (it waits
                    // for PacketGate).
                    by.served = this;
                    carrier = by;
                    // Before the result: with the result the client sends new requests again, and the ones it sent
                    // before the loss have to come first. It also sets the client's count, so the result is the next.
                    by.Enqueue(LinkPacket.RetransmitRequest(sequence, received).ToArray());
                    foreach (byte[] packet in missed) {
                        by.Enqueue(packet);
                    }
                    held = false;
                    (again, bytes) = (missed.Count, sent.Bytes);
                }
                Limits?.EndHold(this);
                holdTimer?.Dispose();
                MarkReceived(Environment.TickCount64);
                OnResumed();
            } finally {
                Monitor.Exit(PacketGate);
            }
        } finally {
            Monitor.Exit(HoldGate);
        }

        // A close that began meanwhile may not have seen the new connection.
        if (Closing) {
            by.Cut();
            return true;
        }
        Logger.Information("{Session} goes on from {New}: {Count} packets ({Bytes} bytes) sent again", this, by.name, again, bytes);
        if (by.Closing) { // it ended before it carried this session
            LinkLost(by);
        }
        return true;
    }

    // The session is over: what it kept and its place among the held ones.
    private void EndResume() {
        Limits?.EndHold(this);
        if (window is { } sent) {
            lock (sent) {
                sent.Release();
            }
        }
    }

    // Closes the socket alone, on whatever thread saw the loss: nothing is waited for.
    private void CloseLink() {
        sendFailed = true;
        try {
            EndQueue();
        } catch (ObjectDisposedException) { }
        try {
            if (client != null) {
                client.LingerState = new LingerOption(true, 0);
            }
        } catch (Exception) { /* already closed */ }
        try {
            if (client != null) {
                CloseClient();
            }
        } catch (Exception ex) {
            Logger.Debug(ex, "CloseClient failed");
        }
        End();
    }

    // The socket is closed: counted once (ConnectionLimits).
    private void End() {
        if (Interlocked.Exchange(ref ended, 1) == 0) {
            Ended?.Invoke(this);
        }
    }
}
