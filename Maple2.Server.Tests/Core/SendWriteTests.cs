using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Maple2.PacketLib.Crypto;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Tools;
using CoreSession = Maple2.Server.Core.Network.Session;

namespace Maple2.Server.Tests.Core;

// How a session's packets reach its socket: what waits together in one write, in order, and nothing waits for more.
public class SendWriteTests {
    private const int HeaderSize = 6;

    private sealed class LinkSession(TcpClient client) : CoreSession(client) {
        protected override PatchType Type => PatchType.Ignore;
        // One the worker cannot send.
        public void QueueNothing() {
            ((System.Collections.Concurrent.BlockingCollection<(byte[], int)>) Field("sendQueue")).Add((null!, 5));
            ((SendSignal) Field("sendSignal")).Wake();
        }

        public bool Idle => ((SendSignal) Field("sendSignal")).Waits;

        private object Field(string name) => typeof(CoreSession).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(this)!;
    }

    // The session's stream: notes the writes, and holds them while Open is not set.
    private sealed class Writes(Socket socket) : NetworkStream(socket) {
        public readonly List<int> Sizes = [];
        public readonly ManualResetEventSlim Open = new(true);
        public readonly ManualResetEventSlim Held = new();
        public volatile bool Fails;

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) {
            lock (Sizes) Sizes.Add(count);
            if (!Open.IsSet) Held.Set();
            Open.Wait(cancellationToken);
            if (Fails) throw new System.IO.IOException("no connection");
            return base.WriteAsync(buffer, offset, count, cancellationToken);
        }
    }

    private sealed class Link : IDisposable {
        public readonly LinkSession Session;
        public readonly Writes Stream;
        private readonly TcpClient client = new() { ReceiveTimeout = 10000 };
        private readonly MapleCipher.Decryptor cipher;
        private readonly byte[] data = new byte[1 << 20];
        private int have;

        public Link() {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            client.Connect(IPAddress.Loopback, ((IPEndPoint) listener.LocalEndpoint).Port);
            TcpClient server = listener.AcceptTcpClient();
            listener.Stop();
            Session = new LinkSession(server);
            Stream = new Writes(server.Client);
            typeof(CoreSession).GetField("networkStream", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Session, Stream);
            Session.Start();
            while (have < HeaderSize || have < HeaderSize + BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(2))) Fill();
            cipher = new MapleCipher.Decryptor(CoreSession.VERSION, BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(HeaderSize + 10)), WireOps.BlockIv);
            Next(); // the hello is plain, but the cipher goes on with its header
            lock (Stream.Sizes) Stream.Sizes.Clear();
        }

        public byte[] Next() {
            while (true) {
                int used = cipher.TryDecrypt(new ReadOnlySequence<byte>(data, 0, have), out PoolByteReader packet);
                if (used > 0) {
                    using (packet) {
                        Buffer.BlockCopy(data, used, data, 0, have -= used);
                        return packet.ReadBytes(packet.Available);
                    }
                }
                Fill();
            }
        }

        private void Fill() {
            int n = client.GetStream().Read(data, have, data.Length - have);
            Assert.That(n, Is.GreaterThan(0), "the connection is open");
            have += n;
        }

        // The worker runs and has nothing to send: it takes the next packet when it is woken, not before.
        public void Settle() {
            Session.Send(Packet(-1, 20));
            Next();
            Assert.That(SpinWait.SpinUntil(() => Session.Idle, 10000), Is.True);
            lock (Stream.Sizes) Stream.Sizes.Clear();
        }

        public int[] Sizes() {
            lock (Stream.Sizes) return Stream.Sizes.ToArray();
        }

        // Sends the first packet, whose write is held, and the others behind it.
        public void SendTogether(byte[][] packets) {
            Stream.Open.Reset();
            Session.Send(packets[0]);
            Assert.That(Stream.Held.Wait(10000), Is.True);
            foreach (byte[] packet in packets[1..]) Session.Send(packet);
            Stream.Open.Set();
        }

        public void Dispose() {
            Stream.Open.Set();
            client.Dispose();
            Session.Dispose();
        }
    }

    private static byte[] Packet(int number, int length) {
        byte[] packet = new byte[length];
        BinaryPrimitives.WriteUInt16LittleEndian(packet, (ushort) SendOp.UserSync);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(2), number);
        return packet;
    }

    [Test]
    public void WhatWaits_GoesInOneWrite_InItsOrder() {
        using var link = new Link();
        byte[][] packets = Enumerable.Range(0, 100).Select(i => Packet(i, 40 + i)).ToArray();
        link.SendTogether(packets);
        foreach (byte[] packet in packets) {
            Assert.That(link.Next(), Is.EqualTo(packet));
        }
        Assert.That(link.Sizes(), Is.EqualTo(new[] { packets[0].Length + HeaderSize, packets[1..].Sum(packet => packet.Length + HeaderSize) }));
    }

    [Test]
    public void AWrite_HasALimit() {
        using var link = new Link();
        byte[][] packets = Enumerable.Range(0, 100).Select(i => Packet(i, 3_000)).Append(Packet(100, 300_000)).Append(Packet(101, 6)).ToArray();
        link.SendTogether(packets);
        foreach (byte[] packet in packets) {
            Assert.That(link.Next(), Is.EqualTo(packet));
        }
        int[] sizes = link.Sizes();
        Assert.That(sizes.Sum(), Is.EqualTo(packets.Sum(packet => packet.Length + HeaderSize)));
        Assert.That(sizes.Where(size => size < 300_000).Max(), Is.LessThan(16 * 1024 + 3_000 + HeaderSize));
        Assert.That(sizes, Has.Length.LessThan(25));
    }

    [Test]
    public void APacketAlone_IsNotHeldBack() {
        using var link = new Link();
        for (int i = 0; i < 20; i++) {
            byte[] packet = Packet(i, 30);
            link.Session.Send(packet);
            Assert.That(link.Next(), Is.EqualTo(packet)); // before another one is sent
        }
        Assert.That(link.Sizes(), Has.Length.EqualTo(20));
    }

    // One array for all of a field's players: each connection encrypts it on its own and none of them alters it.
    [Test]
    public void ASharedPacket_ReachesEachSession_Unaltered() {
        using var first = new Link();
        using var second = new Link();
        for (int i = 0; i < 50; i++) {
            byte[] shared = Packet(i, 40 + i);
            byte[] before = shared.ToArray();
            first.Session.SendShared(shared);
            second.Session.SendShared(shared);
            Assert.That(first.Next(), Is.EqualTo(before));
            Assert.That(second.Next(), Is.EqualTo(before));
            Assert.That(shared, Is.EqualTo(before));
            Assert.That(first.Session.GetLastSentPacket(SendOp.UserSync), Is.SameAs(shared));
        }
    }

    [Test]
    public void ACallersBuffer_MayBeUsedAgain_WhileItsPacketWaits() {
        using var link = new Link();
        byte[] buffer = Packet(0, 40);
        link.Stream.Open.Reset();
        link.Session.Send(buffer);
        Assert.That(link.Stream.Held.Wait(10000), Is.True);
        for (int i = 1; i < 20; i++) {
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(2), i);
            link.Session.Send(buffer);
        }
        Array.Fill(buffer, (byte) 0xFF);
        link.Stream.Open.Set();
        for (int i = 0; i < 20; i++) {
            Assert.That(link.Next(), Is.EqualTo(Packet(i, 40)));
        }
        Assert.That(link.Session.GetLastSentPacket(SendOp.UserSync), Is.EqualTo(Packet(19, 40)));
    }

    // The last packet tells the player why the session ends: it still arrives behind what waited before it.
    [TestCase(false)]
    [TestCase(true)]
    public void TheLastPacketBeforeTheEnd_Arrives(bool reset) {
        using var link = new Link();
        byte[][] packets = Enumerable.Range(0, 60).Select(i => Packet(i, 1000)).Append(Packet(60, 40)).ToArray();
        link.Stream.Open.Reset();
        foreach (byte[] packet in packets) link.Session.Send(packet);
        Assert.That(link.Stream.Held.Wait(10000), Is.True);
        var closing = new Thread(() => {
            if (reset) link.Session.CutAfterSend();
            else link.Session.Disconnect();
        });
        closing.Start();
        Assert.That(closing.Join(100), Is.False, "the close waits for the write");
        link.Stream.Open.Set();
        foreach (byte[] packet in packets) {
            Assert.That(link.Next(), Is.EqualTo(packet));
        }
        Assert.That(closing.Join(10000), Is.True);
    }

    // A client that reads slower than the server sends, but takes a little now and then, so no write times out.
    [Test]
    public void AClientThatFallsTooFarBehind_IsClosed() {
        using var link = new Link();
        link.Stream.Open.Reset();
        byte[] packet = Packet(0, 64 * 1024);
        int fits = CoreSession.MAX_WAITING_BYTES / packet.Length;
        link.Session.Send(packet); // in the write that is held
        Assert.That(link.Stream.Held.Wait(10000), Is.True);
        for (int i = 0; i < fits; i++) link.Session.Send(packet);
        Assert.That(SpinWait.SpinUntil(() => link.Session.Closed, 300), Is.False, "what fits waits");
        link.Session.Send(packet);
        Assert.That(SpinWait.SpinUntil(() => link.Session.Closed, 10000), Is.True);
    }

    // What was sent no longer counts.
    [Test]
    public void AClientThatKeepsUp_StaysHoweverMuchItGets() {
        using var link = new Link();
        byte[] packet = Packet(0, 64 * 1024);
        for (int i = 0; i < 3 * CoreSession.MAX_WAITING_BYTES / packet.Length; i++) {
            link.Session.Send(packet);
            link.Next();
        }
        Assert.That(link.Session.Closed, Is.False);
    }

    private const int NEVER = 600_000;
    private readonly int limitMs = SendHold.LimitMs;

    [TearDown]
    public void RestoreTheHold() {
        SendHold.End();
        SendHold.LimitMs = limitMs;
    }

    // What a field's update sends to a player, with and without the hold: the same packets in the same order, in one write.
    [TestCase(false)]
    [TestCase(true)]
    public void AnUpdatesPackets_KeepTheirOrder(bool hold) {
        SendHold.LimitMs = NEVER;
        using var first = new Link();
        using var second = new Link();
        for (int update = 0; update < 5; update++) {
            first.Settle();
            second.Settle();
            byte[][] sent = Enumerable.Range(0, 60).Select(i => Packet(update * 100 + i, 40 + i)).ToArray();
            if (hold) SendHold.Begin();
            foreach (byte[] packet in sent) {
                first.Session.Send(packet);
                second.Session.SendShared(packet);
            }
            SendHold.End();
            foreach (byte[] packet in sent) {
                Assert.That(first.Next(), Is.EqualTo(packet));
                Assert.That(second.Next(), Is.EqualTo(packet));
            }
            int bytes = sent.Sum(packet => packet.Length + HeaderSize);
            Assert.That(first.Sizes().Sum(), Is.EqualTo(bytes));
            Assert.That(second.Sizes().Sum(), Is.EqualTo(bytes));
            if (hold) {
                Assert.That(first.Sizes(), Has.Length.EqualTo(1));
                Assert.That(second.Sizes(), Has.Length.EqualTo(1));
            }
        }
    }

    // An update that saves, or runs on a busy machine: its packets arrive while it still runs, and so do its later ones.
    [Test]
    public void AnUpdateThatTakesLong_HoldsNothingBack() {
        using var link = new Link();
        SendHold.Begin();
        for (int i = 0; i < 5; i++) {
            link.Session.Send(Packet(i, 40));
            Assert.That(link.Next(), Is.EqualTo(Packet(i, 40)));
            Assert.That(SendHold.Active, Is.True);
        }
    }

    // An answer from outside the update goes at once, and what the update queued before it goes first.
    [Test]
    public void AnotherThreadsPacket_DoesNotWaitForTheUpdate() {
        SendHold.LimitMs = NEVER;
        using var link = new Link();
        link.Settle();
        SendHold.Begin();
        link.Session.Send(Packet(0, 40));
        link.Session.Send(Packet(1, 40));
        Assert.That(SpinWait.SpinUntil(() => link.Sizes().Length > 0, 100), Is.False, "the update goes on");
        var other = new Thread(() => link.Session.Send(Packet(2, 40)));
        other.Start();
        for (int i = 0; i < 3; i++) {
            Assert.That(link.Next(), Is.EqualTo(Packet(i, 40)));
        }
        other.Join();
        link.Session.Send(Packet(3, 40));
        SendHold.End();
        Assert.That(link.Next(), Is.EqualTo(Packet(3, 40)));
    }

    // A player between two fields: both updates send to the same connection.
    [Test]
    public void TwoUpdates_SendToOneSession() {
        SendHold.LimitMs = NEVER;
        using var link = new Link();
        SendHold.Begin();
        link.Session.Send(Packet(0, 40));
        var other = new Thread(() => {
            SendHold.Begin();
            link.Session.Send(Packet(1, 40));
            SendHold.End();
        });
        other.Start();
        other.Join();
        SendHold.End();
        Assert.That(link.Next(), Is.EqualTo(Packet(0, 40)));
        Assert.That(link.Next(), Is.EqualTo(Packet(1, 40)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void TheLastPacketOfAnUpdate_ArrivesBeforeTheEnd(bool reset) {
        SendHold.LimitMs = NEVER;
        using var link = new Link();
        link.Settle(); // a sender that still starts would look at the queue without a wake
        SendHold.Begin();
        link.Session.Send(Packet(0, 40));
        link.Session.Send(Packet(1, 40));
        if (reset) link.Session.CutAfterSend();
        else link.Session.Disconnect();
        Assert.That(link.Next(), Is.EqualTo(Packet(0, 40)));
        Assert.That(link.Next(), Is.EqualTo(Packet(1, 40)));
    }

    // A client that takes nothing: the update and the others go on, and it is closed when too much waits for it.
    [Test]
    public void AClientThatTakesNothing_HoldsNeitherTheUpdateNorTheOthers() {
        SendHold.LimitMs = NEVER;
        using var slow = new Link();
        using var good = new Link();
        slow.Stream.Open.Reset();
        byte[] large = Packet(0, 64 * 1024);
        int updates = CoreSession.MAX_WAITING_BYTES / large.Length + 2;
        for (int i = 0; i < updates; i++) {
            SendHold.Begin();
            slow.Session.Send(large);
            good.Session.Send(Packet(i, 40));
            SendHold.End();
            Assert.That(good.Next(), Is.EqualTo(Packet(i, 40)));
        }
        Assert.That(SpinWait.SpinUntil(() => slow.Session.Closed, 10000), Is.True);
        Assert.That(good.Session.Closed, Is.False);
    }

    // Fields and other threads at once, with holds that are ended by their update and by the watch: nothing is lost or
    // left waiting, and each thread's packets keep their order.
    [Test]
    public void ManyThreads_LoseNoPacket() {
        const int threads = 6;
        const int count = 3000;
        SendHold.LimitMs = 1;
        using var link = new Link();
        Thread[] senders = Enumerable.Range(0, threads).Select(thread => new Thread(() => {
            for (int i = 0; i < count; i++) {
                if (thread > 0 && i % 7 == 0) SendHold.Begin();
                link.Session.Send(Packet(thread * 1_000_000 + i, 20));
                if (thread > 0 && i % 7 == 6) SendHold.End();
                if (i % 500 == 0) Thread.Sleep(3);
            }
            SendHold.End();
        })).ToArray();
        foreach (Thread sender in senders) sender.Start();
        int[] next = new int[threads];
        for (int i = 0; i < threads * count; i++) {
            int number = BinaryPrimitives.ReadInt32LittleEndian(link.Next().AsSpan(2));
            Assert.That(number % 1_000_000, Is.EqualTo(next[number / 1_000_000]++));
        }
        foreach (Thread sender in senders) sender.Join();
        Assert.That(next, Is.All.EqualTo(count));
    }

    // The worker itself closes the session then: it does not wait for its own end.
    [TestCase(false)]
    [TestCase(true)]
    public void AWorkerThatCannotSend_EndsTheSessionAtOnce(bool write) {
        using var link = new Link();
        link.Session.Send(Packet(0, 40));
        link.Next();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        if (write) {
            link.Stream.Fails = true;
            link.Session.Send(Packet(1, 40));
        } else {
            link.Session.QueueNothing();
        }
        Assert.That(SpinWait.SpinUntil(() => link.Session.Closed, 10000), Is.True);
        Assert.That(watch.ElapsedMilliseconds, Is.LessThan(1500));
    }
}
