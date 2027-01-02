using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Maple2.PacketLib.Crypto;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using CoreSession = Maple2.Server.Core.Network.Session;

namespace Maple2.Server.Tests.Core;

// A session that agreed on SessionResume, over real connections: it is held when its connection is lost, and goes on
// with the client's next one with nothing lost and nothing twice.
public class SessionResumeTests {
    private const int HeaderSize = 6;
    private const SendOp State = SendOp.Notice; // any packet of the game
    private const RecvOp Request = RecvOp.UserChat; // any request of the client
    private const int Wait = 5000;

    private sealed class HeldSession(TcpClient client, TimeSpan hold) : CoreSession(client) {
        public readonly List<int> Requests = [];
        public volatile bool MayHold = true;
        public int HeldCount;
        public int ResumedCount;
        public int Disposes;
        public int Loops;
        public Action? WhenHeld;
        public Action<int>? WhenRequest;

        protected override PatchType Type => PatchType.Ignore;
        protected override TimeSpan HoldTime => hold;
        protected override bool Holdable => MayHold;

        public object Gate => InlineGate;

        public void Agree(params ServerExtension[] extensions) => Extensions = ExtensionSet.Of(extensions);

        public PacketCompressionTests.Output? Stream;
        protected override PacketCompressor NewCompressor() => new(Stream = new PacketCompressionTests.Output());

        // As after the key exchange: packets are compressed from here on.
        public void LogIn() => AccountId = 1;

        public void Record() {
            OnPacket += (_, packet) => {
                if (packet.Read<RecvOp>() == Request) {
                    int request = packet.ReadInt();
                    lock (Requests) Requests.Add(request);
                    WhenRequest?.Invoke(request);
                }
            };
            OnLoop += () => Interlocked.Increment(ref Loops);
        }

        public int[] Got() {
            lock (Requests) return Requests.ToArray();
        }

        public bool ResumeOn(CoreSession by, int sequence) => Resume(by, sequence, Bytes(SendOp.Reconnect, 1));

        protected override void OnHeld() {
            HeldCount++;
            WhenHeld?.Invoke();
        }

        protected override void OnResumed() => ResumedCount++;

        protected override void Dispose(bool disposing) {
            Interlocked.Increment(ref Disposes);
            base.Dispose(disposing);
        }
    }

    private static byte[] Bytes(SendOp op, int value) {
        byte[] packet = new byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(packet, (ushort) op);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(2), value);
        return packet;
    }

    private static byte[] Bytes(RecvOp op, int value) => Bytes((SendOp) WireOps.Number(op), value);

    // The client's side of a connection, with the numbers and the kept packets it takes from one to the next.
    private sealed class Client : IDisposable {
        private readonly object gate = new();
        private readonly List<(int Number, byte[] Packet)> kept = [];
        private TcpClient tcp = null!;
        private MapleCipher.Encryptor cipher = null!;
        private int sent;
        public int Received;
        // The count at the loss: what comes on the next connection is not counted until the server's RetransmitRequest.
        public int LastReceived;
        private bool resuming;
        public bool AnswersPing = true;
        public int CountError;
        // The packets in compressed frames (the extension PacketCompression), and the frames; each connection is its own stream.
        public int Unpacked, Frames;
        public readonly List<int> States = [];
        private readonly List<SendOp> ops = [];

        public CoreSession Connect(Func<TcpClient, CoreSession> make) {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var next = new TcpClient();
            next.Connect(IPAddress.Loopback, ((IPEndPoint) listener.LocalEndpoint).Port);
            CoreSession session = make(listener.AcceptTcpClient());
            listener.Stop();
            session.Start();
            var hello = new byte[HeaderSize + 19];
            next.GetStream().ReadExactly(hello);
            lock (gate) {
                if (!resuming) {
                    LastReceived = Received;
                }
                resuming = true;
                tcp = next;
                cipher = new MapleCipher.Encryptor(CoreSession.VERSION, BitConverter.ToUInt32(hello, HeaderSize + 6), WireOps.BlockIv);
            }
            var decryptor = new MapleCipher.Decryptor(CoreSession.VERSION, BitConverter.ToUInt32(hello, HeaderSize + 10), WireOps.BlockIv);
            new Thread(() => Read(next, decryptor, hello)) { IsBackground = true }.Start();
            return session;
        }

        // The counts start behind ResponseKey.
        public void Login() {
            lock (gate) {
                Write(Bytes(RecvOp.ResponseKey, 0));
                sent = 0;
                Received = 0;
                resuming = false;
            }
        }

        public void Send(int request, bool lost = false) {
            lock (gate) {
                byte[] packet = Bytes(Request, request);
                kept.Add((++sent, packet));
                if (!lost) {
                    Write(packet);
                }
            }
        }

        public int[] Got() {
            lock (gate) return States.ToArray();
        }

        public SendOp[] Ops() {
            lock (gate) return ops.ToArray();
        }

        public void Drop() {
            tcp.LingerState = new LingerOption(true, 0);
            tcp.Close();
        }

        public void Dispose() => tcp.Dispose();

        private void Write(byte[] packet) {
            ByteWriter frame = cipher.Encrypt(packet, 0, packet.Length);
            try {
                tcp.GetStream().Write(frame.Buffer, 0, frame.Length);
            } catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException) { /* lost */ }
        }

        private void Read(TcpClient from, MapleCipher.Decryptor decryptor, byte[] hello) {
            // The hello is not encrypted, but the cipher's state goes on with its header.
            byte[] data = new byte[1 << 20];
            hello.CopyTo(data, 0);
            int length = hello.Length;
            bool greeted = false;
            var frames = new PacketCompressionTests.Reader();
            try {
                while (true) {
                    int n = from.GetStream().Read(data, length, data.Length - length);
                    if (n == 0) return;
                    length += n;
                    while (true) {
                        int used = decryptor.TryDecrypt(new ReadOnlySequence<byte>(data, 0, length), out PoolByteReader packet);
                        if (used <= 0) break;
                        using (packet) {
                            lock (gate) {
                                if (greeted && tcp == from) {
                                    byte[] bytes = packet.ReadBytes(packet.Available);
                                    if (PacketCompressionTests.IsFrame(bytes)) {
                                        Frames++;
                                        foreach (byte[] one in frames.Unpack(bytes)) {
                                            Unpacked++;
                                            Take(new ByteReader(one));
                                        }
                                    } else {
                                        Take(new ByteReader(bytes));
                                    }
                                }
                                greeted = true;
                            }
                        }
                        Buffer.BlockCopy(data, used, data, 0, length -= used);
                    }
                }
            } catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException) { /* closed */ }
        }

        private void Take(ByteReader packet) {
            Received++;
            SendOp op = WireOps.Sending(packet.Read<ushort>());
            ops.Add(op);
            if (packet.Available < 4) return;
            int value = packet.ReadInt();
            switch (op) {
                case State:
                    States.Add(value);
                    return;
                case SendOp.Ping:
                    kept.RemoveAll(entry => entry.Number <= value);
                    sent++;
                    if (AnswersPing) {
                        Write(Bytes(RecvOp.Pong, Received + CountError));
                    }
                    return;
                case SendOp.FinalizeReconnect:
                    Received = value;
                    resuming = false;
                    int seen = packet.ReadInt();
                    Write(Bytes(RecvOp.ReconnectUnk, seen));
                    kept.RemoveAll(entry => entry.Number <= seen);
                    sent = seen;
                    for (int i = 0; i < kept.Count; i++) {
                        kept[i] = (++sent, kept[i].Packet);
                        Write(kept[i].Packet);
                    }
                    Write(Bytes(RecvOp.FinalizeReconnect, sent));
                    return;
            }
        }
    }

    private static HeldSession Login(Client client, double holdSeconds = 60, bool agreed = true, bool compressed = false) {
        var session = (HeldSession) client.Connect(tcp => {
            var made = new HeldSession(tcp, TimeSpan.FromSeconds(holdSeconds));
            made.Agree([.. agreed ? [ServerExtension.SessionResume] : Array.Empty<ServerExtension>(), .. compressed ? [ServerExtension.PacketCompression] : Array.Empty<ServerExtension>()]);
            made.LogIn();
            made.Record();
            return made;
        });
        client.Login();
        client.Send(0);
        Until(() => session.Got().Length == 1, "the first request came in");
        return session;
    }

    private static CoreSession Reconnect(Client client, HeldSession session, bool expected = true) {
        CoreSession by = client.Connect(tcp => {
            var made = new HeldSession(tcp, TimeSpan.Zero);
            made.Agree(session.Extensions.Has(ServerExtension.PacketCompression) ? [ServerExtension.SessionResume, ServerExtension.PacketCompression] : []);
            return made;
        });
        // The request itself is unnumbered here: the client's own sending does the numbering.
        Assert.That(session.ResumeOn(by, client.LastReceived), Is.EqualTo(expected));
        return by;
    }

    private static void Send(CoreSession session, params int[] values) {
        foreach (int value in values) {
            byte[] packet = Bytes(State, value);
            session.Send(packet);
        }
    }

    // States long enough to be compressed one by one. A short one goes out plain when the send worker finds it alone, so
    // whether short ones ever make a stream depends on how fast that thread is.
    private static void SendCompressed(CoreSession session, params int[] values) {
        foreach (int value in values) {
            byte[] packet = new byte[PacketCompressor.MIN_BYTES];
            Bytes(State, value).CopyTo(packet, 0);
            session.Send(packet);
        }
    }

    private static void Until(Func<bool> condition, Func<string> what) {
        if (!SpinWait.SpinUntil(condition, Wait)) {
            Assert.Fail(what());
        }
    }

    private static string Inside(CoreSession session) => string.Join(", ", new[] { "held", "holdOver", "windowOff", "waitsForAck", "waitsForEnd",
        "received", "disconnecting", "disposed", "sendFailed" }.Select(name => $"{name} {typeof(CoreSession).GetField(name,
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(session)}"));

    private static void Until(Func<bool> condition, string what) => Assert.That(SpinWait.SpinUntil(condition, Wait), Is.True, what);

    private static void Hold(Client client, HeldSession session) {
        client.Drop();
        Until(() => session.Held && session.HeldCount == 1, "held");
    }

    private static int[] Range(int first, int last) => Enumerable.Range(first, last - first + 1).ToArray();

    // A field's update holds its packets (SendHold) while the connection is lost and the client comes back on another one:
    // what it sent before the loss, in between and after the resume arrives once and in order.
    [Test]
    public void ALossAndAResumeInsideAnUpdate_LoseNothingAndRepeatNothing() {
        using var client = new Client();
        using HeldSession session = Login(client);
        int limit = SendHold.LimitMs;
        SendHold.LimitMs = 600_000; // only the update's end, or another thread's packet, sends
        CoreSession? by = null;
        try {
            SendHold.Begin();
            Send(session, 1, 2, 3);
            Hold(client, session);
            Send(session, 4, 5);
            var network = new Thread(() => by = Reconnect(client, session)) { IsBackground = true };
            network.Start();
            Assert.That(network.Join(Wait), Is.True, "the resume does not wait for the update");
            Send(session, 6, 7);
            SendHold.End();
            Until(() => client.Got().Length >= 7, () => $"all came: {string.Join(" ", client.Got())}; {Inside(session)}");
            Send(session, 8);
            Until(() => client.Got().Length >= 8, "the connection goes on");
            Assert.That(client.Got(), Is.EqualTo(Range(1, 8)));
        } finally {
            SendHold.End();
            SendHold.LimitMs = limit;
            by?.Dispose();
        }
    }

    // A packet the global client lacks never reaches it, so it may not count as sent: the client's number would be
    // another one from then on, and the session could not be resumed.
    [Test]
    public void APacketTheClientLacks_IsNotCounted() {
        if (!Maple2.Tools.ClientVersion.IsGms2) Assert.Ignore("CLIENT_VERSION=12 needed");
        using var client = new Client();
        using HeldSession session = Login(client);
        Send(session, 1);
        session.Send(Bytes(SendOp.DpsStat, 9));
        session.Send(WireNumbers.Lacks(SendOp.ItemMerge, 0));
        Send(session, 2);
        Until(() => client.Got().Length == 2, "the states came");

        Hold(client, session);
        Send(session, 3);
        session.Send(Bytes(SendOp.HomeBlock, 9));
        using CoreSession by = Reconnect(client, session);
        Send(session, 4);
        Until(() => client.Got().Length >= 4, "all came");
        Assert.That(client.Got(), Is.EqualTo(Range(1, 4)));
        Assert.That(session.GetLastSentPacket(SendOp.DpsStat), Is.Null);
    }

    [Test]
    public void ALostConnection_HoldsTheSession_AndAResumeSendsWhatWasMissed() {
        using var client = new Client();
        using HeldSession session = Login(client);
        Send(session, 1, 2, 3);
        Until(() => client.Got().Length == 3, "the first states came");

        Hold(client, session);
        client.Send(1, lost: true); // written into the dead connection
        Send(session, 4, 5);
        Assert.That(session.Closed, Is.False);

        using CoreSession by = Reconnect(client, session);
        Send(session, 6);
        Until(() => client.Got().Length == 6 && session.Got().Length == 2 && session.ResumedCount == 1, "all came");
        client.Send(2);
        Until(() => session.Got().Length == 3, "new requests come in");

        Assert.Multiple(() => {
            Assert.That(client.Got(), Is.EqualTo(Range(1, 6)));
            Assert.That(session.Got(), Is.EqualTo(new[] { 0, 1, 2 }));
            Assert.That(session.Held, Is.False);
            Assert.That(session.ResumedCount, Is.EqualTo(1));
            Assert.That(session.Disposes, Is.Zero);
        });
    }

    // The common case of a changed network: the server has not seen the end of the old connection.
    [Test]
    public void AConnectionTheServerStillThinksOpen_IsClosedByTheResume() {
        using var client = new Client();
        using HeldSession session = Login(client);
        Send(session, 1, 2);
        Until(() => client.Got().Length == 2, "the first states came");
        client.Send(1, lost: true);

        // The old connection is never closed here.
        using CoreSession by = Reconnect(client, session);
        Send(session, 3);
        Until(() => client.Got().Length == 3 && session.Got().Length == 2, "all came");

        Assert.Multiple(() => {
            Assert.That(client.Got(), Is.EqualTo(Range(1, 3)));
            Assert.That(session.Got(), Is.EqualTo(new[] { 0, 1 }));
            Assert.That(session.HeldCount, Is.EqualTo(1), "it was held in between, with all a hold does");
            Assert.That(session.Closed, Is.False);
        });
    }

    [Test]
    public void ASecondLossBeforeTheClientAnswered_LosesNothing() {
        using var client = new Client();
        using HeldSession session = Login(client);
        Send(session, 1, 2);
        Until(() => client.Got().Length == 2, "the first states came");
        Hold(client, session);
        client.Send(1, lost: true);
        Send(session, 3);

        // A connection that dies before anything reaches the client.
        var dead = new Client();
        CoreSession first = dead.Connect(tcp => new HeldSession(tcp, TimeSpan.Zero));
        dead.Received = 0;
        dead.Drop();
        session.ResumeOn(first, client.Received);
        Until(() => session.Held && session.HeldCount == 2, "held again");
        Send(session, 4);

        using CoreSession by = Reconnect(client, session);
        Until(() => client.Got().Length == 4 && session.Got().Length == 2, "all came");
        Assert.That(client.Got(), Is.EqualTo(Range(1, 4)));
        Assert.That(session.Got(), Is.EqualTo(new[] { 0, 1 }));
    }

    // Compressed, every connection starts a stream of its own and the packets are counted, not the frames.
    [TestCase(false)]
    [TestCase(true)]
    public void ManyLossesUnderTraffic_LoseNothingAndRepeatNothing(bool compressed) {
        using var client = new Client();
        using HeldSession session = Login(client, compressed: compressed);
        int state = 0;
        bool stop = false;
        var sender = new Thread(() => {
            while (!Volatile.Read(ref stop)) {
                Send(session, ++state);
                if (state % 50 == 0) Thread.Sleep(1);
            }
        });
        sender.Start();
        int request = 0;
        for (int round = 0; round < 20; round++) {
            for (int i = 0; i < 20; i++) client.Send(++request);
            Thread.Sleep(20);
            if (round % 2 == 0) {
                client.Drop();
                client.Send(++request, lost: true);
            }
            Reconnect(client, session);
        }
        client.Send(++request);
        Volatile.Write(ref stop, true);
        sender.Join();
        Until(() => client.Got().Length >= state && session.Got().Length >= request + 1,
            () => $"all came: {client.Got().Length} of {state}, {session.Got().Length} of {request + 1}; {Inside(session)}");

        Assert.That(client.Got(), Is.EqualTo(Range(1, state)));
        Assert.That(session.Got(), Is.EqualTo(Range(0, request)));
        Assert.That(session.Disposes, Is.Zero);
        Assert.That(client.Unpacked, compressed ? Is.GreaterThan(client.Frames) : Is.Zero);
    }

    [Test]
    public void AHoldThatNobodyResumes_ClosesOnce() {
        using var client = new Client();
        using HeldSession session = Login(client, holdSeconds: 0.5);
        int loops = session.Loops;
        Hold(client, session);
        Until(() => session.Closed && session.Disposes > 0, "closed after the hold");
        Thread.Sleep(300);
        Assert.Multiple(() => {
            Assert.That(session.Disposes, Is.EqualTo(1));
            Assert.That(session.Loops, Is.GreaterThan(loops + 1), "its scheduler ran while held");
        });
        using var late = new Client();
        CoreSession by = late.Connect(tcp => new HeldSession(tcp, TimeSpan.Zero));
        Assert.That(session.ResumeOn(by, client.Received), Is.False);
        Assert.That(by.Closed, Is.False, "refusing is the caller's");
        by.Dispose();
    }

    // A client that loads sends nothing, and a handler may take long: neither may look like a lost connection to it.
    [Test]
    public void AQuietSession_StillSendsToItsClient() {
        TimeSpan quiet = TimeSpan.FromMilliseconds(300);
        using var client = new Client();
        using HeldSession session = Login(client);
        using var handler = new ManualResetEventSlim();
        using var inHandler = new ManualResetEventSlim();
        session.WhenRequest = _ => {
            inHandler.Set();
            handler.Wait(TimeSpan.FromSeconds(10));
        };
        client.Send(1);
        Assert.That(inHandler.Wait(TimeSpan.FromSeconds(5)), Is.True);
        try {
            session.Send(Bytes(SendOp.Reconnect, 7));
            session.KeepAlive(quiet, TimeSyncPacket.Request);
            Thread.Sleep(quiet * 2);
            session.KeepAlive(quiet, TimeSyncPacket.Request);
            session.KeepAlive(quiet, TimeSyncPacket.Request);
            Until(() => TimeSyncs(client) > 0, "the client gets a packet beside the handler");
        } finally {
            handler.Set();
        }

        Hold(client, session);
        int kept = session.KeptBytes;
        Thread.Sleep(quiet * 2);
        session.KeepAlive(quiet, TimeSyncPacket.Request);
        Assert.Multiple(() => {
            Assert.That(TimeSyncs(client), Is.EqualTo(1), "only when nothing else was sent");
            Assert.That(session.KeptBytes, Is.EqualTo(kept), "nothing for a held one");
        });

        static int TimeSyncs(Client client) {
            return client.Ops().Count(op => op == SendOp.ResponseTimeSync);
        }
    }

    // A lost connection frees its place among the open ones, so the held sessions have a limit of their own.
    [Test]
    public void OneAddress_HasALimitOfHeldSessions() {
        var limits = new ConnectionLimits(0, 1, 0);
        using var client = new Client();
        using var other = new Client();
        using var third = new Client();
        using HeldSession session = Login(client);
        using HeldSession second = Login(other);
        using HeldSession last = Login(third);
        limits.Add(session);
        limits.Add(second);
        limits.Add(last);

        Hold(client, session);
        other.Drop();
        Until(() => second.Closed, "one more is closed at the loss");
        Assert.That(second.HeldCount, Is.Zero);
        using CoreSession by = Reconnect(client, session);
        Until(() => session.ResumedCount == 1, "the held one comes back");
        Hold(third, last);
        last.Disconnect();
        Until(() => last.Disposes == 1, "closed");
        Assert.That(limits.Hold(second, IPAddress.Loopback), Is.True, "a resume and an end make room");
    }

    [Test]
    public void AHoldOverItsSize_Ends() {
        using var client = new Client();
        using HeldSession session = Login(client);
        Hold(client, session);
        byte[] large = new byte[64 * 1024];
        BinaryPrimitives.WriteUInt16LittleEndian(large, (ushort) State);
        for (int i = 0; i <= CoreSession.RESUME_WINDOW_BYTES / large.Length; i++) {
            session.Send(large);
        }
        Until(() => session.Closed, "closed");
        Assert.That(session.Disposes, Is.EqualTo(1));
    }

    [Test]
    public void AConnectedClient_ConfirmsWhatItGot() {
        using var client = new Client();
        using HeldSession session = Login(client);
        byte[] large = new byte[16 * 1024];
        BinaryPrimitives.WriteUInt16LittleEndian(large, (ushort) State);
        for (int i = 0; i < 400; i++) {
            session.Send(large);
            if (i % 8 == 0) Thread.Sleep(2);
        }
        Until(() => session.KeptBytes < 128 * 1024, "the confirmed packets are dropped");
    }

    [Test]
    public void AClientThatCountsWrong_GoesOn_ButIsNotHeld() {
        using var client = new Client { CountError = 1 };
        using HeldSession session = Login(client);
        byte[] large = new byte[70 * 1024];
        BinaryPrimitives.WriteUInt16LittleEndian(large, (ushort) State);
        session.Send(large);
        Until(() => client.Ops().Contains(SendOp.Ping), "asked");
        client.Send(1);
        Until(() => session.Got().Length == 2, "goes on");
        client.Drop();
        Until(() => session.Closed, "closed at the loss");
        Assert.That(session.HeldCount, Is.Zero);
    }

    [Test]
    public void WithoutTheExtension_ALossClosesAtOnce_AndNothingIsAdded() {
        using var client = new Client();
        using HeldSession session = Login(client, agreed: false);
        for (int i = 1; i <= 2000; i++) {
            Send(session, i);
        }
        Until(() => client.Got().Length == 2000, "all came");
        Assert.That(client.Ops().Distinct(), Is.EqualTo(new[] { State }), "no packet of the connection's own");
        client.Drop();
        Until(() => session.Closed, "closed");
        Assert.That(session.HeldCount, Is.Zero);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ASessionThatMayNotBeHeld_ClosesAtTheLoss(bool leaves) {
        using var client = new Client();
        using HeldSession session = Login(client);
        if (leaves) session.Leaves = true;
        else session.MayHold = false;
        client.Drop();
        Until(() => session.Closed, "closed");
        Assert.That(session.HeldCount, Is.Zero);
        Assert.That(session.Disposes, Is.EqualTo(1));
    }

    [Test]
    public void ADisconnectWhileHeld_EndsTheHold() {
        using var client = new Client();
        using HeldSession session = Login(client);
        Hold(client, session);
        session.Disconnect();
        Until(() => session.Closed, "closed");
        Assert.That(session.Disposes, Is.EqualTo(1));
        using CoreSession by = Reconnect(client, session, expected: false);
    }

    [Test]
    public void ADisconnectAfterAResume_ClosesTheNewConnection() {
        using var client = new Client();
        using HeldSession session = Login(client);
        Hold(client, session);
        using CoreSession by = Reconnect(client, session);
        Until(() => session.ResumedCount == 1, "resumed");
        session.Disconnect();
        Until(() => session.Closed && by.Closed, "both closed");
        Assert.That(session.Disposes, Is.EqualTo(1));
    }

    // A handler that closes the session while the next resume waits for it to end: neither waits for the other.
    [Test]
    public void ACloseByAHandler_DoesNotWaitForAResumeThatWaitsForIt() {
        using var client = new Client();
        using HeldSession session = Login(client);
        Hold(client, session);
        using CoreSession by = Reconnect(client, session);
        Until(() => session.ResumedCount == 1, "resumed");
        using var inHandler = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        long took = -1;
        session.WhenRequest = _ => {
            inHandler.Set();
            go.Wait(Wait);
            long start = Environment.TickCount64;
            session.Disconnect();
            Interlocked.Exchange(ref took, Environment.TickCount64 - start);
        };
        client.Send(1);
        Assert.That(inHandler.Wait(Wait), Is.True);

        using var next = new Client();
        CoreSession second = next.Connect(tcp => new HeldSession(tcp, TimeSpan.Zero));
        bool resumed = true;
        var resume = new Thread(() => resumed = session.ResumeOn(second, client.Received));
        resume.Start();
        Until(() => session.Held, "the resume took the session off its connection and waits for the handler");
        go.Set();
        Until(() => Interlocked.Read(ref took) >= 0, "the close ended");
        Assert.That(resume.Join(Wait), Is.True);
        second.Dispose();
        Assert.Multiple(() => {
            Assert.That(took, Is.LessThan(3000));
            Assert.That(resumed, Is.False);
            Assert.That(session.HeldCount, Is.EqualTo(1), "nothing is saved for a hold that is none");
            Assert.That(session.Disposes, Is.EqualTo(1));
        });
    }

    // A move that begins between the loss and the hold (its save is written beside the field's thread): the session is
    // not held, so the hold's save does not run into the move's, and it closes.
    // A handler on the field's thread closes the session while the client goes on sending: the receive thread would wait for
    // that thread with the next packet, and the close for the receive thread.
    [TestCase(false)]
    [TestCase(true)]
    public void ACloseOnTheFieldsThread_DoesNotWaitForThePacketsThatStillCome(bool resumable) {
        using var client = new Client();
        using HeldSession session = Login(client, agreed: resumable);
        object field = new();
        session.WhenRequest = _ => { lock (field) { } };
        long took;
        lock (field) {
            // The close first, as it is when the handler runs: a packet before it would wait for this thread in its handler.
            var sender = new Thread(() => {
                SpinWait.SpinUntil(() => session.Closing, Wait);
                for (int i = 1; i < 40; i++) {
                    Thread.Sleep(10);
                    client.Send(i);
                }
            });
            var watch = System.Diagnostics.Stopwatch.StartNew();
            sender.Start();
            session.CutAfterSend();
            took = watch.ElapsedMilliseconds;
            sender.Join();
        }
        Assert.That(took, Is.InRange(450, 1500));
        Assert.That(session.Got(), Is.EqualTo(new[] { 0 }), "a session that closes handles nothing");
    }

    // A held session has no connection, so it keeps no stream either; the next connection makes its own.
    [Test]
    public void ALostConnection_GivesItsStreamBack() {
        using var client = new Client();
        using HeldSession session = Login(client, compressed: true);
        SendCompressed(session, 1, 2, 3);
        Until(() => client.Got().Length == 3, "the first states came");
        PacketCompressionTests.Output first = session.Stream!;
        Hold(client, session);
        Until(() => first.Closed, "the lost connection's stream is closed");
        var by = (HeldSession) Reconnect(client, session);
        SendCompressed(session, 4, 5);
        Until(() => client.Got().Length == 5, "the later states came");
        Assert.That(session.Stream, Is.SameAs(first));
        Assert.That(by.Stream!.Closed, Is.False);
        session.Disconnect();
        Until(() => by.Stream.Closed, "the new connection's stream is closed");
    }

    [Test]
    public void AMoveThatBeginsBeforeTheHold_IsNotHeld() {
        using var client = new Client();
        using HeldSession session = Login(client);
        using var inHandler = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        session.WhenRequest = _ => {
            inHandler.Set();
            go.Wait(Wait);
        };
        client.Send(1);
        Assert.That(inHandler.Wait(Wait), Is.True);

        using var next = new Client();
        CoreSession second = next.Connect(tcp => new HeldSession(tcp, TimeSpan.Zero));
        bool resumed = true;
        var resume = new Thread(() => resumed = session.ResumeOn(second, client.Received));
        resume.Start();
        Until(() => session.Held, "the session is off its connection and the hold waits for the handler");
        session.MayHold = false;
        go.Set();
        Assert.That(resume.Join(Wait), Is.True);
        Until(() => session.Closed, "closed");
        second.Dispose();
        Assert.Multiple(() => {
            Assert.That(resumed, Is.False);
            Assert.That(session.HeldCount, Is.Zero);
        });
    }

    // A move (a portal, the channel change, the way home, the quit) runs on the field's thread while the receive thread
    // waits for it, and its save takes the InlineGate: the receive thread has it only around a handler of its own.
    [Test]
    public void APacketThatWaitsForAnotherThread_DoesNotHoldTheInlineGate() {
        using var client = new Client();
        using HeldSession session = Login(client);
        bool free = false;
        using var handled = new ManualResetEventSlim();
        session.WhenRequest = _ => {
            var field = new Thread(() => {
                free = Monitor.TryEnter(session.Gate, 1000);
                if (free) Monitor.Exit(session.Gate);
            });
            field.Start();
            field.Join();
            handled.Set();
        };
        client.Send(1);
        Assert.That(handled.Wait(Wait), Is.True);
        Assert.That(free, Is.True);
    }

    [Test]
    public void ASequenceThatWasNeverSent_IsRefused_AndTheHoldGoesOn() {
        using var client = new Client();
        using HeldSession session = Login(client);
        Send(session, 1);
        Until(() => client.Got().Length == 1, "came");
        Hold(client, session);
        using var other = new Client();
        CoreSession wrong = other.Connect(tcp => new HeldSession(tcp, TimeSpan.Zero));
        Assert.That(session.ResumeOn(wrong, 1000), Is.False);
        Assert.That(session.Held, Is.True);
        wrong.Dispose();
        using CoreSession by = Reconnect(client, session);
        Send(session, 2);
        Until(() => client.Got().Length == 2, "goes on");
    }

    // A held position does not pile up, and what only the lost connection could use is not sent to the next.
    [Test]
    public void WhileHeld_OnlyTheNewestMovementWaits() {
        using var client = new Client();
        using HeldSession session = Login(client);
        Hold(client, session);
        int before = session.KeptBytes;
        for (int i = 0; i < 1000; i++) {
            byte[] sync = Bytes(SendOp.UserSync, 77);
            session.Send(sync);
        }
        byte[] beat = Bytes(SendOp.RequestHeartbeat, 1);
        session.Send(beat);
        Assert.That(session.KeptBytes - before, Is.EqualTo(6));
    }

    [Test]
    public void TheRequest_IsNotInTheLogs() {
        byte[] request = [(byte) RecvOp.Reconnect, 0, .. Enumerable.Repeat((byte) 0xAB, 32)];
        Assert.That(CoreSession.RecvText(request), Does.Not.Contain("AB AB"));
        Assert.That(CoreSession.TstText((short) RecvOp.Reconnect, request), Does.Not.Contain("ABAB"));
    }

    [TestCase(null, 60)]
    [TestCase("0", 0)]
    [TestCase("30", 30)]
    [TestCase("-1", 60)]
    [TestCase("x", 60)]
    [TestCase("999999", 600)]
    public void TheHoldTime_IsASetting(string? value, int seconds) {
        Assert.That(Target.ParseSessionHold(value), Is.EqualTo(TimeSpan.FromSeconds(seconds)));
    }

    // What the kept packets cost a client that agreed on the extension, on a field where 100 others move: a round of
    // 100 movement packets every 100 ms to each of 20 sessions, over real connections; the same without the extension, and
    // while the sessions are held. A field's thread sends these, so it is what its tick pays. Prints only.
    [Test]
    [Explicit("measurement")]
    public void CostOnABusyField() {
        const int sessions = 20;
        const int movers = 100;
        const int rounds = 80;
        for (int pair = 0; pair < 4; pair++) { // the first pair warms up
            foreach (string what in pair % 2 == 0 ? new[] { "without", "agreed", "held" } : ["held", "agreed", "without"]) {
                Client[] clients = Enumerable.Range(0, sessions).Select(_ => new Client()).ToArray();
                HeldSession[] all = clients.Select(client => Login(client, agreed: what != "without")).ToArray();
                if (what == "held") {
                    foreach (Client client in clients) client.Drop();
                    Until(() => all.All(session => session.Held), "every session is held");
                }
                var packet = new byte[70];
                BinaryPrimitives.WriteUInt16LittleEndian(packet, (ushort) SendOp.UserSync);
                var watch = new System.Diagnostics.Stopwatch();
                int peak = 0;
                long sum = 0, allocated = 0;
                for (int round = 0; round < rounds; round++) {
                    long next = Environment.TickCount64 + 100;
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    watch.Start();
                    for (int mover = 0; mover < movers; mover++) {
                        packet = (byte[]) packet.Clone();
                        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(2), mover);
                        foreach (HeldSession session in all) session.Send(packet);
                    }
                    watch.Stop();
                    allocated += GC.GetAllocatedBytesForCurrentThread() - before;
                    foreach (HeldSession session in all) {
                        peak = Math.Max(peak, session.KeptBytes);
                        sum += session.KeptBytes;
                    }
                    Thread.Sleep((int) Math.Max(0, next - Environment.TickCount64));
                }
                const int count = sessions * movers * rounds;
                TestContext.Out.WriteLine($"pair {pair} {what,-7}: {watch.Elapsed.TotalNanoseconds / count:F0} ns and " +
                    $"{allocated / count} B allocated a packet; kept a session: {sum / rounds / sessions} B on average, {peak} B at most");
                foreach (HeldSession session in all) session.Dispose();
                foreach (Client client in clients) client.Dispose();
            }
        }
    }
}
