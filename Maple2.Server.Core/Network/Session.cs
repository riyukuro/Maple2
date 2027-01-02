using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Maple2.Model.Enum;
using Maple2.PacketLib.Crypto;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Tools;
using Maple2.Tools.Extensions;
using Serilog;

namespace Maple2.Server.Core.Network;

public enum PatchType : byte {
    Delete = 0,
    Patch = 1,
    Ignore = 2,
}

public abstract partial class Session : IDisposable {
    public static readonly uint VERSION = ClientVersion.Number; // 2525: KMS2 2022-04-13
    private static readonly uint BLOCK_IV = ClientVersion.IsGms2 ? 12u : 23u; // TODO: should this be variable

    private const int HANDSHAKE_SIZE = 19;
    private const int STOP_TIMEOUT = 2000;

    // Send timeout to prevent indefinite blocking (in milliseconds)
    private const int SEND_TIMEOUT_MS = 5000;
    // The send worker puts what waits in its queue into one write, up to about this much: about eleven full TCP packets,
    // and little enough that a slow line takes it within the time a write has.
    private const int WRITE_BYTES = 16 * 1024;
    // The packets that may wait for a client (chosen here): many times the longest map entry, and more than a resume sends
    // again. One that reads slower than this server sends, but never so slow that a write times out, would else fill the memory.
    public const int MAX_WAITING_BYTES = 8 * 1024 * 1024;

    // A client frame starts with a header: its sequence (2 bytes) and the length of the packet after it (4 bytes).
    private const int FRAME_HEADER_SIZE = 6;
    private const int FRAME_LENGTH_OFFSET = 2;

    // The longest packet a client may send before its login: the version, the login, the key and log lines.
    public const int MAX_FRAME_BEFORE_LOGIN = 16 * 1024;
    // The longest one after it. The client cuts every string at 65535 characters, and its longest packets (a composed
    // score, a map script) carry one text of that length beside a title, which is 64 KB or 128 KB each.
    public const int MAX_FRAME = 256 * 1024;

    public SessionState State { get; set; }

    public EventHandler<string>? OnError;
    public EventHandler<IByteReader>? OnPacket;
    public Action? OnLoop;

    private bool disposed;
    // True once the socket is closed (Dispose ran).
    public bool Closed => disposed;
    private int disconnecting; // 0 = not disconnecting, 1 = disconnect in progress/already triggered (reentrancy guard)
    private volatile bool sendFailed; // set on first SendRaw failure to stop send queue drain
    private long lastReceivedMs = Environment.TickCount64;
    private long lastAskMs = long.MinValue / 2;
    private int unansweredAsks;
    private readonly uint siv;
    private readonly uint riv;

    private readonly string name;
    private readonly TcpClient client;
    // The client's address (null when the socket has none, as a test session's).
    public IPAddress? RemoteAddress { get; }
    private readonly NetworkStream networkStream;
    private readonly MapleCipher.Encryptor sendCipher;
    private readonly MapleCipher.Decryptor recvCipher;

    private readonly Thread thread;
    private readonly QueuedPipeScheduler pipeScheduler;
    private readonly Pipe recvPipe;

    // Send queue for non-blocking sends
    private readonly BlockingCollection<(byte[] packet, int length)> sendQueue = new(new ConcurrentQueue<(byte[], int)>());
    // What the send worker waits for, and not the queue itself: one wake for all that a field's update sends (SendHold).
    private readonly SendSignal sendSignal = new();
    // Sends the queue; made with the first packet (StartSendWorker), so a connection that never logs in has none.
    private volatile Thread? sendWorkerThread;
    private readonly object sendWorkerLock = new();
    private long waitingBytes;
    private int overfull; // 1: too much waits, the close is on its way

    public long AccountId { get; protected set; }
    public long CharacterId { get; protected set; }
    // True once the client logged in on this connection: it may send long packets from then on.
    protected virtual bool LoggedIn => AccountId != 0;
    internal bool WaitsForLogin => !LoggedIn && !Carries;

    // Closes a connection that does not log in (Target.LoginWait).
    private Timer? loginTimer;
    // While a handler runs when the wait is over (a login being answered), it is looked at again after this time.
    private static readonly TimeSpan LoginRecheck = TimeSpan.FromSeconds(1);

    // Called once the socket is closed (ConnectionLimits).
    internal Action<Session>? Ended { get; set; }
    internal ConnectionLimits? Limits { get; set; }
    private readonly ConcurrentDictionary<SendOp, byte[]> lastSentPackets = [];
    // One line for each kind of packet the global client lacks, for the whole server.
    private static readonly ConcurrentDictionary<string, bool> loggedLacks = [];

    protected abstract PatchType Type { get; }
    protected readonly ILogger Logger = Log.Logger.ForContext<Session>();
    public readonly DropLogLimiter DropLog = new();
    private DropLogLimiter? clientLog;
    private DropLogLimiter? clientErrorLog;
    // The lines a client's own log may write to the server's log (LogSend): its errors have a limit of their own, so
    // plain lines never hold one back.
    public DropLogLimiter ClientLog => LazyInitializer.EnsureInitialized(ref clientLog);
    public DropLogLimiter ClientErrorLog => LazyInitializer.EnsureInitialized(ref clientErrorLog);
    public readonly UnhandledOpLog UnhandledOps = new();

    protected Session(TcpClient tcpClient) {
        thread = new Thread(StartInternal);
        pipeScheduler = new QueuedPipeScheduler();
        var options = new PipeOptions(
            readerScheduler: pipeScheduler,
            writerScheduler: pipeScheduler,
            useSynchronizationContext: false
        );
        recvPipe = new Pipe(options);

        // Allow client to close immediately
        tcpClient.LingerState = new LingerOption(true, 0);
        name = tcpClient.Client.RemoteEndPoint?.ToString() ?? "Unknown";
        RemoteAddress = (tcpClient.Client.RemoteEndPoint as IPEndPoint)?.Address;

        byte[] sivBytes = RandomNumberGenerator.GetBytes(4);
        byte[] rivBytes = RandomNumberGenerator.GetBytes(4);
        siv = BitConverter.ToUInt32(sivBytes);
        riv = BitConverter.ToUInt32(rivBytes);

        client = tcpClient;
        networkStream = tcpClient.GetStream();
        sendCipher = new MapleCipher.Encryptor(VERSION, siv, BLOCK_IV);
        recvCipher = new MapleCipher.Decryptor(VERSION, riv, BLOCK_IV);
    }

    // Before the packet is queued: a close ends the queue and then waits for the worker, so it finds the worker of every
    // packet that got in.
    private void StartSendWorker() {
        // No socket (a session made without its constructor): the queue is read by whoever made it.
        if (sendWorkerThread != null || networkStream == null) return;

        lock (sendWorkerLock) {
            if (sendWorkerThread != null) return;
            var worker = new Thread(SendWorker) {
                Name = $"SendWorker-{name}",
                IsBackground = true,
            };
            worker.Start();
            sendWorkerThread = worker;
        }
    }

    ~Session() => Dispose(false);

    public void Dispose() {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing) {
        if (disposed) return;

        disposed = true;
        State = SessionState.Disconnected;
        loginTimer?.Dispose();
        holdTimer?.Dispose();
        EndResume();
        carrier?.Cut();
        try {
            Complete();
        } catch (Exception ex) {
            Logger.Debug(ex, "Complete() threw during Dispose");
        }
        try {
            // The session's own thread (it handles the packets) would only wait for itself.
            if (Thread.CurrentThread != thread) {
                thread.Join(STOP_TIMEOUT);
            }
        } catch (Exception ex) {
            Logger.Debug(ex, "thread.Join failed");
        }
        try {
            CloseClient();
        } catch (Exception ex) {
            Logger.Debug(ex, "CloseClient failed");
        }
        End();
        served?.LinkLost(this); // closed by itself, not with the session it carried
    }

    protected void Complete() {
        recvPipe.Writer.Complete();
        recvPipe.Reader.Complete();
        pipeScheduler.Complete();
        EndQueue();
    }

    // No more packets: the worker sends what waits and ends.
    private void EndQueue() {
        sendQueue?.CompleteAdding();
        sendSignal?.Wake();
    }

    // Closes in order (FIN after the send queue is drained): for a session that was sent a last packet that tells
    // the client what happens (a move to another server, a result or a notice), and for a close the client asked
    // for. The client shows nothing of its own for such a close. Anything else is closed with Cut.
    public void Disconnect([CallerMemberName] string caller = "", [CallerLineNumber] int line = 0, [CallerFilePath] string filePath = "") {
        Close(false, caller, line, filePath);
    }

    // The first close decides how the socket closes; a later Cut or Disconnect changes nothing.
    private void Close(bool reset, string caller, int line, string filePath, int settleMs = 0) {
        if (disposed) return;

        if (Interlocked.Exchange(ref disconnecting, 1) == 1) return;
        Logger.Information("Disconnected {Session} at {Caller} in {FilePath} on line {LineNumber}", this, caller, filePath, line);

        // A resumed session's packets are in the queue of the connection that carries it.
        carrier?.Close(reset, caller, line, filePath, settleMs);

        // Drain the send queue before disposing — ensures queued packets (e.g. migration)
        // are delivered to the client before the connection is closed.
        try { EndQueue(); } catch (ObjectDisposedException) { }
        try {
            // A write that failed closes the session from the worker itself, which would only wait for itself.
            if (Thread.CurrentThread != sendWorkerThread) {
                sendWorkerThread?.Join(STOP_TIMEOUT);
            }
        } catch (Exception ex) {
            Logger.Debug(ex, "SendWorker drain join failed");
        }

        // Graceful close: linger 0 turns Close into an RST, which can drop the just-sent last packet (GameToLogin) under wine.
        // Close gracefully after the drain: FIN first, short linger.
        if (reset && settleMs > 0 && !sendFailed) {
            Thread.Sleep(settleMs);
        }

        try {
            if (reset) {
                client.LingerState = new LingerOption(true, 0);
            } else {
                client.LingerState = new LingerOption(true, 2);
                client.Client.Shutdown(SocketShutdown.Send);
            }
        } catch (Exception) { /* already closed */ }

        Dispose();
    }

    // Closes the session so that the client learns of it. The client shows its lost-connection notice only when
    // its socket closes with an error (CGameSocket::OnClose); after an orderly close it shows nothing and stays
    // where it is. So the socket is reset here: for every close that the client did not ask for and was not told
    // of by a last packet.
    public void Cut([CallerMemberName] string caller = "", [CallerLineNumber] int line = 0, [CallerFilePath] string filePath = "") {
        Close(true, caller, line, filePath);
    }

    // The time (Environment.TickCount64) the last packet of the client arrived at; the session's start before one.
    public long LastReceivedMs => Interlocked.Read(ref lastReceivedMs);

    // True when no further packet of the client is handled (PacketRouter): a game session that made the save of its
    // move to another server.
    public virtual bool DropsPackets => false;

    // Ops the client also sends to this server that only the other server handles (the login server's for a game
    // session): PacketRouter drops them without the unhandled-op line or count.
    public virtual IReadOnlySet<RecvOp> OpsHandledElsewhere => NoOps;

    // The extensions this server offered in its hello (empty with SERVER_EXTENSIONS=false).
    public ExtensionSet ExtensionsOffered { get; protected internal set; } = ExtensionSet.Empty;

    // The extensions this connection agreed on: the offer the client also asked for after its ResponseVersion. Empty
    // for the original client and for any client that did not ask, so nothing beyond the retail packets is sent.
    public ExtensionSet Extensions { get; protected internal set; } = ExtensionSet.Empty;

    // At most one channel load answer per ChannelLoadWait on a connection (ExtensionHandler): the client asks each time a
    // channel list opens, and each answer is a World call.
    public const long ChannelLoadWait = 1000;
    private long channelLoadAt; // 0: none sent yet

    // True when a channel load answer may go out at now (Environment.TickCount64, never 0), which then starts the
    // next wait.
    public bool TakeChannelLoadTurn(long now) {
        long last = Interlocked.Read(ref channelLoadAt);
        if (last != 0 && now - last < ChannelLoadWait) {
            return false;
        }
        return Interlocked.CompareExchange(ref channelLoadAt, now, last) == last;
    }

    // The client has no copy of the balance tables whose hash it got (ExtensionCommand.BalanceTables).
    public virtual void OnBalanceAsk() { }

    // False for an op the session takes no packet of yet (PacketRouter drops it): a game session before its login.
    public virtual bool AcceptsPacket(RecvOp op) => true;
    // True for such an op that the client sends then by the rules: it is dropped without a line in the log.
    public virtual bool ExpectsEarly(RecvOp op) => false;
    // A packet of such an op that the session does take, and has taken when this returns true.
    public virtual bool TakesEarly(RecvOp op, IByteReader reader) => false;
    private static readonly IReadOnlySet<RecvOp> NoOps = new HashSet<RecvOp>();

    // Held by PacketRouter around each handler it runs on the receive thread. A game session's move save takes it to
    // set its flag (GameSession.MigrationSave), so the save never runs beside such a handler: one that already runs
    // ends first, and one read after the flag is set is dropped.
    // Made on first use (a session built without its constructor, as the tests make one, has it too).
    protected internal object InlineGate => LazyInitializer.EnsureInitialized(ref inlineGate);
    private object? inlineGate;

    // The packets this connection may send (PacketRouter). Made on first use, as the gate above.
    public PacketBudget PacketBudget => LazyInitializer.EnsureInitialized(ref packetBudget);
    private PacketBudget? packetBudget;

    // The earliest time the packet that is handled now can have been made at (SendGap), LastReceivedMs without a silence
    // before it. For the receive thread.
    public long ReceivedSince { get; private set; } = Environment.TickCount64;
    private readonly SendGap sendGap = new();

    private void MarkPacket(long now) {
        ReceivedSince = sendGap.Take(now);
        MarkReceived(now);
    }

    public void MarkReceived(long now) {
        Interlocked.Exchange(ref lastReceivedMs, now);
        Interlocked.Exchange(ref unansweredAsks, 0);
    }

    // The heartbeats sent since the last packet of the client arrived. Asks that follow each other faster than
    // `minGapMs` count as one, so a round that was held up and then runs twice does not count twice.
    public int UnansweredAsks => Volatile.Read(ref unansweredAsks);

    public void MarkAsked(long now, long minGapMs) {
        if (now - Interlocked.Read(ref lastAskMs) < minGapMs) {
            return;
        }

        Interlocked.Exchange(ref lastAskMs, now);
        Interlocked.Increment(ref unansweredAsks);
    }

    // The time the socket is left alone after the send queue is drained and before a reset, so that the client
    // has read the last packet by then: a reset drops what the client has not read yet (chosen here).
    private const int LAST_PACKET_SETTLE_MS = 500;

    // A reset like Cut, for a session that was just sent an error the client shows but does not leave on: the
    // error arrives first, then the client learns that the connection is gone.
    public void CutAfterSend([CallerMemberName] string caller = "", [CallerLineNumber] int line = 0, [CallerFilePath] string filePath = "") {
        Close(true, caller, line, filePath, LAST_PACKET_SETTLE_MS);
    }

    public bool Connected() {
        if (disposed) {
            return false;
        }

        Socket socket = client.Client;
        return !((socket.Poll(1000, SelectMode.SelectRead) && (socket.Available == 0)) || !socket.Connected);
    }

    public void Start() {
        if (disposed) {
            throw new ObjectDisposedException("Session has been disposed.");
        }
        if (client == null) {
            throw new InvalidOperationException("Cannot start a session without a client.");
        }

        if (Target.LoginWait > TimeSpan.Zero) {
            loginTimer = new Timer(_ => LoginWaitOver(), null, Target.LoginWait, Timeout.InfiniteTimeSpan);
        }
        thread.Start();
    }

    // The client logs in at once on each connection it opens (its login, or the key of a move). One that has not by now
    // is closed; not while a handler runs, which may be the login: ending the account's other session takes long.
    private void LoginWaitOver() {
        try {
            if (disposed || !WaitsForLogin) return;

            if (!Monitor.TryEnter(InlineGate)) {
                loginTimer?.Change(LoginRecheck, Timeout.InfiniteTimeSpan);
                return;
            }
            try {
                if (!WaitsForLogin) return;
            } finally {
                Monitor.Exit(InlineGate);
            }

            Logger.Information("Closing {Session}: no login within {Wait}", this, Target.LoginWait);
            Disconnect();
        } catch (Exception ex) {
            Logger.Debug(ex, "The end of the login wait failed");
        }
    }

    public void Send(params byte[] packet) => SendInternal(packet, packet.Length);

    public void Send(ByteWriter packet) => SendInternal(packet.Buffer, packet.Length);

    // A packet that goes to many sessions: all of them queue this one array, so nobody may write to it any more.
    public void SendShared(byte[] packet) => SendInternal(packet, packet.Length, packet);

    public override string ToString() => $"{GetType().Name} from {name}";


    private void StartInternal() {
        try {
            PerformHandshake(); // Perform handshake to initialize connection

            // Pipeline tasks can be run asynchronously
            Task writeTask = WriteRecvPipe(client.Client, recvPipe.Writer);
            Task readTask = ReadRecvPipe(recvPipe.Reader);
            Task.WhenAll(writeTask, readTask).ContinueWith(t => {
                if (t.IsFaulted) {
                    Logger.Debug(t.Exception, "Pipeline aggregate fault account={AccountId} char={CharacterId}", AccountId, CharacterId);
                } else if (t.IsCanceled) {
                    Logger.Debug("Pipeline tasks cancelled account={AccountId} char={CharacterId}", AccountId, CharacterId);
                }
                CloseClient();
            });

            while (!disposed && pipeScheduler.OutputAvailableAsync().Result) {
                pipeScheduler.ProcessQueue();
                RunLoop();
            }
        } catch (Exception ex) {
            if (!disposed) {
                Logger.Error(ex, "Exception on session thread");
            }
            served?.Cut();
        } finally { Cut(); }
    }

    // What this session offers when Target.ServerExtensions is on.
    protected virtual ExtensionSet Offer => ExtensionSet.Implemented;

    // The hello (RequestVersion) this session opens with, before the frame header. It also sets the offer the client's
    // ResponseVersion is matched against (ExtensionsOffered).
    public ByteWriter WriteHello() {
        ExtensionSet offer = Target.ServerExtensions ? Offer : ExtensionSet.Empty;
        var handshake = new ByteWriter(HANDSHAKE_SIZE + (offer.IsEmpty ? 0 : ExtensionBlock.Size(offer)));
        handshake.Write<SendOp>(SendOp.RequestVersion);
        handshake.Write<uint>(VERSION);
        handshake.Write<uint>(riv);
        handshake.Write<uint>(siv);
        handshake.Write<uint>(BLOCK_IV);
        handshake.WriteByte((byte) Type);
        // The original client reads the 19 bytes above and ignores the rest of the frame; a client with extensions
        // answers the offer after its ResponseVersion.
        if (!offer.IsEmpty) {
            ExtensionBlock.Write(handshake, offer);
        }
        ExtensionsOffered = offer;
        return handshake;
    }

    private void PerformHandshake() {
        ByteWriter handshake = WriteHello();
        // No encryption for handshake
        using PoolByteWriter packet = sendCipher.WriteHeader(handshake.Buffer, 0, handshake.Length);
        SendRaw(packet.Buffer, packet.Length);
    }

    private async Task WriteRecvPipe(Socket socket, PipeWriter writer) {
        try {
            FlushResult result = default;
            do {
                if (disposed) break;

                Memory<byte> memory = writer.GetMemory();
                int bytesRead;

                try {
                    bytesRead = await socket.ReceiveAsync(memory, SocketFlags.None);
                } catch (SocketException sockEx) when (sockEx.SocketErrorCode is SocketError.OperationAborted or SocketError.Interrupted) {
                    // Expected when the session is closed here. SocketErrorCode names it on every system; ErrorCode is the
                    // system's own number (995 and 10004 on Windows, 125 and 4 on Linux).
                    Logger.Debug("Socket closed during receive (code {ErrorCode}) account={AccountId} char={CharacterId}",
                        sockEx.ErrorCode, AccountId, CharacterId);
                    break;
                } catch (ObjectDisposedException) when (disposed) {
                    // The same, closed just before the receive began
                    Logger.Debug("Socket closed before receive account={AccountId} char={CharacterId}", AccountId, CharacterId);
                    break;
                }

                if (bytesRead <= 0 || disposed) {
                    break;
                }

                // Check if writer was completed before advancing
                try {
                    writer.Advance(bytesRead);
                    result = await writer.FlushAsync();
                } catch (InvalidOperationException) when (disposed) {
                    // Writer was completed/disposed during advance or flush
                    Logger.Debug("Pipe writer completed during operation account={AccountId} char={CharacterId}", AccountId, CharacterId);
                    break;
                } catch (ArgumentOutOfRangeException) when (disposed) {
                    // Invalid byte count during disposal
                    Logger.Debug("Pipe writer advance failed during disposal account={AccountId} char={CharacterId}", AccountId, CharacterId);
                    break;
                }
            } while (!disposed && !result.IsCompleted);

            // The client closed in order: what it sent before is still handled, then ReadRecvPipe closes the session.
            await writer.CompleteAsync();
        } catch (Exception ex) when (disposed) {
            // Suppress exceptions if we're already disposed
            Logger.Debug(ex, "WriteRecvPipe exception during disposal account={AccountId} char={CharacterId}", AccountId, CharacterId);
        } catch (Exception ex) {
            Logger.Debug(ex, "WriteRecvPipe exception account={AccountId} char={CharacterId}", AccountId, CharacterId);
            if ((served ?? this).window == null) {
                Cut();
                return;
            }
            // What arrived before is still handled, then ReadRecvPipe sees the loss.
            try {
                await writer.CompleteAsync();
            } catch (Exception complete) {
                Logger.Debug(complete, "The end of the receive pipe failed");
            }
        }
    }

    // True when the header of the next frame claims more than the client may send. The connection is closed then, before
    // the rest of the frame is taken in. A header that is not complete yet waits for its other bytes.
    private bool IsOverlong(in ReadOnlySequence<byte> buffer) {
        if (buffer.Length < FRAME_HEADER_SIZE) {
            return false;
        }

        Span<byte> field = stackalloc byte[sizeof(int)];
        buffer.Slice(FRAME_LENGTH_OFFSET, sizeof(int)).CopyTo(field);
        int length = BinaryPrimitives.ReadInt32LittleEndian(field);
        int max = WaitsForLogin ? MAX_FRAME_BEFORE_LOGIN : MAX_FRAME;
        if (length >= 0 && length <= max) {
            return false;
        }

        Logger.Information("Closing {Name}: a frame of {Length} bytes, at most {Max} are allowed || AccountId: {AccountId}, CharacterId: {CharacterId}",
            name, length, max, AccountId, CharacterId);
        return true;
    }

    private async Task ReadRecvPipe(PipeReader reader) {
        bool lost = false;
        try {
            ReadResult result;
            do {
                result = await reader.ReadAsync();

                int bytesRead;
                ReadOnlySequence<byte> buffer = result.Buffer;
                while (true) {
                    if (IsOverlong(buffer)) {
                        return;
                    }

                    bytesRead = recvCipher.TryDecrypt(buffer, out PoolByteReader packet);
                    if (bytesRead <= 0) {
                        break;
                    }

                    try {
                        if (ClientVersion.IsGms2) {
                            WireNumbers.ReadGms2(packet.Buffer, packet.Length);
                        }
                        Receive(packet);
                    } finally {
                        packet.Dispose();
                    }
                    // Closed by that packet, or meanwhile: the pipe has taken its memory back, so nothing more is read.
                    if (disposed) {
                        return;
                    }
                    buffer = buffer.Slice(bytesRead);
                }

                reader.AdvanceTo(buffer.Start, buffer.End);
            } while (!disposed && !result.IsCompleted);
            lost = true;
        } catch (Exception ex) {
            // Stop web crawlers
            if (ex.Message.StartsWith("Packet has invalid sequence header")) {
                return;
            }

            if (ex is InvalidOperationException invalidOperation && invalidOperation.Message.Contains("reader was completed")) {
                // Ignore this exception, it happens when the reader is completed, either by the client closing or by the session being disposed.
                // it's not a real error
                return;
            }
            if (!disposed) {
                Logger.Error(ex, "Exception reading recv packet || AccountId: {AccountId}, CharacterId: {CharacterId}", AccountId, CharacterId);
            }
        } finally { LinkEnded(lost); }
    }


    /*
     * Send packet to client
     * packet: packet to send
     * length: length of packet that only includes data
     */
    // Called around each packet this session queues: before it and after it, on the sending thread. A packet sent from
    // either is queued in that place (the game session's sync number goes next to the packets that start one).
    protected virtual void OnSending(byte[] packet, int length) { }

    protected virtual void OnSent(byte[] packet, int length) { }

    // Called with each packet the client sent, decrypted (op code first), before it is handled; on the receiving thread.
    protected virtual void OnReceived(byte[] packet, int length) { }

    // kept: the packet in an array nobody writes to, null for a caller who may use its buffer again.
    private void SendInternal(byte[] packet, int length, byte[]? kept = null) {
        if (disposed || disconnecting == 1 || served != null) return;
        // Here and not where the number is changed: a packet that is counted for a resumed connection must arrive.
        if (ClientVersion.IsGms2 && !WireNumbers.HasGms2(packet.AsSpan(0, length), out string lacked)) {
            if (loggedLacks.TryAdd(lacked, true)) {
                Logger.Information("Not sent, the global client has no {Packet} (said once)", lacked);
            }
            return;
        }
        OnSending(packet, length);
#if DEBUG
        LogSend(packet, length);
#endif
        // One copy for the queue and the last packet of its op code: the worker only reads it (it encrypts into a buffer
        // of its own).
        kept ??= packet.AsSpan(0, length).ToArray();
        if (length >= 2) {
            lastSentPackets[(SendOp) (packet[1] << 8 | packet[0])] = kept;
        }

        // Queue the raw packet for background processing
        if (!(window is { } sent ? SendNumbered(sent, kept) : Enqueue(kept))) return;
        OnSent(packet, length);
    }

    private void SendRaw(byte[] buffer, int length) {
        if (disposed) return;

        try {
            // Use async write with timeout to prevent indefinite blocking
            Task writeTask = networkStream.WriteAsync(buffer, 0, length);
            if (!writeTask.Wait(SEND_TIMEOUT_MS)) {
                sendFailed = true;
                Logger.Warning("SendRaw timeout after {Timeout}ms, disconnecting account={AccountId} char={CharacterId}",
                    SEND_TIMEOUT_MS, AccountId, CharacterId);

                // Observe the task exception to prevent unobserved task exception
                // when the task eventually completes/faults after timeout
                _ = writeTask.ContinueWith(t => {
                    if (t.IsFaulted) {
                        Logger.Debug(t.Exception, "WriteAsync faulted after timeout account={AccountId} char={CharacterId}",
                            AccountId, CharacterId);
                    }
                }, TaskContinuationOptions.OnlyOnFaulted);

                LinkEnded(true);
                return;
            }

            // Check if write actually failed
            if (writeTask.IsFaulted) {
                throw writeTask.Exception?.GetBaseException() ?? new Exception("Write task faulted");
            }
        } catch (Exception ex) when (ex.InnerException is IOException or SocketException || ex is IOException or SocketException) {
            // Connection was closed by the client or is no longer valid
            sendFailed = true;
            Logger.Debug("SendRaw connection closed account={AccountId} char={CharacterId}", AccountId, CharacterId);
            LinkEnded(true);
        } catch (Exception ex) {
            sendFailed = true;
            Logger.Warning(ex, "[LIFECYCLE] SendRaw write failed account={AccountId} char={CharacterId}", AccountId, CharacterId);
            LinkEnded(true);
        }
    }

    // Compressed from the client's login on: what comes before it is small, and a connection that never logs in should
    // not cost the memory. A connection that carries a resumed session is as good as logged in.
    private bool Compresses => Extensions.Has(ServerExtension.PacketCompression) && !WaitsForLogin;

    protected virtual PacketCompressor NewCompressor() => new();

    // The queue's packets, until it is ended and empty.
    private IEnumerable<(byte[] packet, int length)> QueuedPackets() {
        while (true) {
            while (sendQueue.TryTake(out (byte[] packet, int length) next)) {
                yield return next;
            }
            if (sendQueue.IsCompleted) yield break;

            sendSignal.Wait();
        }
    }

    // Nothing is waited for here, so no packet goes out later than its sender wanted (a field's update: all with its end,
    // SendHold). The socket sends each write at once (Server.Accept): with a write for each packet, a burst would be as
    // many TCP packets, and a client whose line loses some would wait for them. A client that takes compressed packets
    // gets those that wait together in one frame.
    private void SendWorker() {
        PacketCompressor? compressor = null;
        bool compressorFailed = false;
        var batch = new List<byte[]>();
        byte[] write = [];
        int written = 0;
        try {
            foreach ((byte[] packet, int length) in QueuedPackets()) {
                Interlocked.Add(ref waitingBytes, -length);
                if (disposed || sendFailed) break;

                int bytes = 0;
                (byte[] packet, int length) next = (packet, length);
                while (true) {
                    bool takes = !compressorFailed && Compresses && PacketCompressor.Takes(next.packet);
                    if (!takes || bytes + next.length > PacketCompressor.BATCH_BYTES) {
                        AddBatch();
                        bytes = 0;
                    }
                    // Never null: Send lets no packet through that the client lacks.
                    byte[] wire = ClientVersion.IsGms2 ? WireNumbers.ForGms2(next.packet)! : next.packet;
                    if (takes) {
                        batch.Add(wire);
                        bytes += next.length;
                    } else {
                        AddFrame(wire, next.length);
                    }
                    if (written >= WRITE_BYTES || disposed || !sendQueue.TryTake(out next)) break;

                    Interlocked.Add(ref waitingBytes, -next.length);
                }
                AddBatch();

                SendRaw(write, written);
                written = 0;
                if (write.Length > 2 * WRITE_BYTES) {
                    write = [];
                }
            }
        } catch (Exception ex) {
            if (!disposed) {
                Logger.Error(ex, "SendWorker exception account={AccountId} char={CharacterId}", AccountId, CharacterId);
            }
            // Nobody sends this connection's packets any more: it ends, or they would pile up behind an open one.
            sendFailed = true;
            try {
                LinkEnded(true);
            } catch (Exception end) {
                Logger.Error(end, "The end of {Session} failed", this);
            }
        } finally {
            DropCompressor();
        }
        return;

        // It holds memory outside the runtime's. Its end writes the stream's last bytes, which can fail like any write to
        // it, and an exception on this thread would end the whole server.
        void DropCompressor() {
            try {
                compressor?.Dispose();
            } catch (Exception ex) {
                Logger.Debug(ex, "The end of a compressed stream failed");
            }
            compressor = null;
        }

        void AddBatch() {
            if (batch.Count == 0) return;

            (byte[] Buffer, int Length)? frame = null;
            if (!compressorFailed && (batch.Count > 1 || batch[0].Length >= PacketCompressor.MIN_BYTES)) {
                try {
                    frame = (compressor ??= NewCompressor()).Pack(batch);
                } catch (Exception ex) {
                    // The client reads plain packets at any time; only the stream cannot go on.
                    compressorFailed = true;
                    Logger.Warning(ex, "Packets to {Session} go on uncompressed", this);
                    DropCompressor();
                }
            }
            if (frame is { } packed) {
                AddFrame(packed.Buffer, packed.Length);
            } else {
                foreach (byte[] plain in batch) {
                    AddFrame(plain, plain.Length);
                }
            }
            batch.Clear();
        }

        void AddFrame(byte[] frame, int length) {
            // Encrypted in the order it is sent
            PoolByteWriter encrypted;
            lock (sendCipher) {
                encrypted = sendCipher.Encrypt(frame, 0, length);
            }
            using (encrypted) {
                if (write.Length < written + encrypted.Length) {
                    Array.Resize(ref write, Math.Max(written + encrypted.Length, Math.Min(write.Length * 2 + 1024, 2 * WRITE_BYTES)));
                }
                Buffer.BlockCopy(encrypted.Buffer, 0, write, written, encrypted.Length);
                written += encrypted.Length;
            }
        }
    }

    public byte[]? GetLastSentPacket(SendOp op) {
        lastSentPackets.TryGetValue(op, out byte[]? packet);
        return packet;
    }

    private void CloseClient() {
        // Must close socket before network stream to prevent lingering
        client.Client?.Close();
        client.Close();
    }

    private void LogSend(byte[] packet, int length) {
        short op = (short) (packet[1] << 8 | packet[0]);
        SendOp opcode = (SendOp) op;
        switch (opcode) {
            case SendOp.UserSync:
            case SendOp.NpcControl:
            case SendOp.ProxyGameObj:
            case SendOp.ResponseTimeSync:
            case SendOp.Stat:
            case SendOp.RequestHeartbeat:
            case SendOp.FurnishingInventory:
            case SendOp.FurnishingStorage:
            case SendOp.Vibrate:
            case SendOp.Insignia:
                break;
            default:
                Logger.Verbose("{Mode} ({Name} - {OpCode}): {Packet}", "SEND".ColorRed(), opcode, $"0x{op:X4}", SendText(packet, length));
                break;
        }
    }

    // What the packet log shows of a sent packet: its bytes, but only the length of the design upload address, which
    // holds the account's upload token, and of the note a player comes back with after a planned restart.
    public static string SendText(byte[] packet, int length) =>
        UgcPacket.IsEndpoint(packet.AsSpan(0, length)) ? $"{length} bytes (an upload address: not shown)"
        : IsNote(packet.AsSpan(0, length), 3) ? $"{length} bytes (a return note: not shown)"
        : packet.ToHexString(length, ' ');

    private void LogRecv(byte[] packet) {
        short op = (short) (packet[1] << 8 | packet[0]);
        RecvOp opcode = (RecvOp) op;
        switch (opcode) {
            case RecvOp.UserSync:
            case RecvOp.RequestTimeSync:
            case RecvOp.GuideObjectSync:
            case RecvOp.RideSync:
            case RecvOp.ResponseHeartbeat:
            case RecvOp.Insignia:
                break;
            default:
                Logger.Verbose("{Mode} ({Name} - {OpCode}): {Packet}", "RECV".ColorGreen(), opcode, $"0x{op:X4}", RecvText(packet));
                TstCapture(op, packet);
                break;
        }
    }

    // What the packet log shows of a received packet: its bytes, but only the length of a login (it holds the password
    // or the ticket), of a request for an account (the password), of a return note and of a reconnect request (it names
    // the account, the character and the machine).
    public static string RecvText(byte[] packet) {
        return (RecvOp) (short) (packet[1] << 8 | packet[0]) switch {
            RecvOp.ResponseLogin => $"{packet.Length} bytes (a login: not shown)",
            RecvOp.Extension when IsRegister(packet) => $"{packet.Length} bytes (a new account: not shown)",
            RecvOp.Extension when IsNote(packet, 2) => $"{packet.Length} bytes (a return note: not shown)",
            RecvOp.Reconnect => $"{packet.Length} bytes (a reconnect: not shown)",
            _ => packet.ToHexString(packet.Length, ' '),
        };
    }

    private static bool IsRegister(ReadOnlySpan<byte> packet) => packet.Length > 2 && packet[2] == (byte) ExtensionCommand.Register;

    // The planned restart's command that carries a note: kind 3 from the server, kind 2 from the client.
    private static bool IsNote(ReadOnlySpan<byte> packet, byte kind) =>
        packet.Length > 3 && (RecvOp) (short) (packet[1] << 8 | packet[0]) == RecvOp.Extension
        && packet[2] == (byte) ExtensionCommand.ServerRestart && packet[3] == kind;

    // LOCAL TEST HOOK: TST_PKT_DIR set -> append each client-sent packet to <dir>/pkt.<CharacterId>.log as "op<TAB>len<TAB>hex"
    public static void TstAppend(long characterId, string line) {
        string? dir = Environment.GetEnvironmentVariable("TST_PKT_DIR");
        if (string.IsNullOrEmpty(dir) || characterId == 0) return;
        try { lock (typeof(Session)) File.AppendAllText(Path.Combine(dir, $"pkt.{characterId}.log"), line + "\n"); } catch (IOException) { }
    }
    private void TstCapture(short op, ReadOnlySpan<byte> packet) {
        TstAppend(CharacterId, TstText(op, packet));
    }

    // The TST_PKT_DIR line of a received packet: a login, a request for an account, a return note or a reconnect shows
    // its length only, as in the packet log (RecvText).
    public static string TstText(short op, ReadOnlySpan<byte> packet) =>
        (RecvOp) op switch {
            RecvOp.ResponseLogin => $"0x{op:X4}\t{packet.Length}\t(a login: not shown)",
            RecvOp.Extension when IsRegister(packet) => $"0x{op:X4}\t{packet.Length}\t(a new account: not shown)",
            RecvOp.Extension when IsNote(packet, 2) => $"0x{op:X4}\t{packet.Length}\t(a return note: not shown)",
            RecvOp.Reconnect => $"0x{op:X4}\t{packet.Length}\t(a reconnect: not shown)",
            _ => $"0x{op:X4}\t{packet.Length}\t{Convert.ToHexString(packet)}",
        };

    public string ExtractIp() {
        string name = Link.name; // a resumed session's client may have come back from another address
        int lastColon = name.LastIndexOf(':');
        if (name.StartsWith('[') && name.Contains(']')) {
            int endBracket = name.IndexOf(']');
            if (endBracket > 1) {
                return name.Substring(1, endBracket - 1);
            }
        }
        if (lastColon > 0) {
            return name[..lastColon];
        }
        return name;
    }
}
