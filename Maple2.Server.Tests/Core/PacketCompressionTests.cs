using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using Maple2.PacketLib.Crypto;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Session;
using CoreSession = Maple2.Server.Core.Network.Session;

namespace Maple2.Server.Tests.Core;

// The extension PacketCompression (Network/PacketCompressor.cs): a client that agreed on it gets the packets of its
// logged in connection as one compressed stream, every other client gets each packet as it is.
[NonParallelizable] // Target is process wide
public class PacketCompressionTests {
    private const int HeaderSize = 6;
    private const uint BlockIv = 23;

    [TearDown]
    public void TearDown() {
        Target.PacketCompression = true;
    }

    // The client's side of the stream.
    internal sealed class Reader {
        private readonly MemoryStream input = new();
        private readonly DeflateStream inflate;

        public Reader() => inflate = new DeflateStream(input, CompressionMode.Decompress);

        // The packets of a frame's packet, which starts with the op and the command.
        public List<byte[]> Unpack(ReadOnlySpan<byte> frame) {
            Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(frame), Is.EqualTo((ushort) SendOp.Extension));
            Assert.That(frame[2], Is.EqualTo((byte) ExtensionCommand.Compressed));
            int at = 3;
            byte[] plain = new byte[Varint(frame, ref at)];
            // Behind what is left: the last bytes of the frame before may not have been read.
            long left = input.Position;
            input.Position = input.Length;
            input.Write(frame[at..]);
            input.Write([0, 0, 0xFF, 0xFF]);
            input.Position = left;
            inflate.ReadExactly(plain);

            var packets = new List<byte[]>();
            for (at = 0; at < plain.Length;) {
                int length = Varint(plain, ref at);
                packets.Add(plain.AsSpan(at, length).ToArray());
                at += length;
            }
            return packets;
        }

        private static int Varint(ReadOnlySpan<byte> from, ref int at) {
            int value = 0;
            for (int shift = 0; ; shift += 7) {
                byte b = from[at++];
                value |= (b & 0x7F) << shift;
                if (b < 0x80) return value;
            }
        }
    }

    private sealed class LinkSession(TcpClient client) : CoreSession(client) {
        protected override PatchType Type => PatchType.Ignore;
        public void Agree(params ServerExtension[] extensions) => Extensions = ExtensionSet.Of(extensions);
        public void LogIn() => AccountId = 1;
        // Packets that wait together: queued before the worker that sends them is there.
        public void Queue(IEnumerable<byte[]> packets) {
            object queue = typeof(CoreSession).GetField("sendQueue", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(this)!;
            foreach (byte[] packet in packets) {
                ((System.Collections.Concurrent.BlockingCollection<(byte[], int)>) queue).Add((packet, packet.Length));
            }
        }
    }

    // A connection of the session and what arrives on it, decrypted, frame by frame.
    private sealed class Link : IDisposable {
        public readonly LinkSession Session;
        private readonly TcpClient client = new();
        private readonly MapleCipher.Decryptor cipher;
        private byte[] data = new byte[1 << 16];
        private int have;

        public Link(params ServerExtension[] agreed) {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            client.Connect(IPAddress.Loopback, ((IPEndPoint) listener.LocalEndpoint).Port);
            Session = new LinkSession(listener.AcceptTcpClient());
            listener.Stop();
            Session.Agree(agreed);
            Session.Start();
            client.ReceiveTimeout = 10000;
            while (have < HeaderSize || have < HeaderSize + BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(2))) Fill();
            cipher = new MapleCipher.Decryptor(CoreSession.VERSION, BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(HeaderSize + 10)), BlockIv);
            Next(); // the hello is plain, but the cipher goes on with its header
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
            if (have == data.Length) Array.Resize(ref data, have * 2);
            int n = client.GetStream().Read(data, have, data.Length - have);
            Assert.That(n, Is.GreaterThan(0), "the connection is open");
            have += n;
        }

        public void Dispose() {
            client.Dispose();
            Session.Dispose();
        }
    }

    private static byte[] Packet(SendOp op, int length, int seed) {
        byte[] packet = new byte[length];
        new Random(seed).NextBytes(packet.AsSpan(2, Math.Min(length - 2, 12)));
        BinaryPrimitives.WriteUInt16LittleEndian(packet, (ushort) op);
        return packet;
    }

    internal static bool IsFrame(byte[] packet) => packet.Length > 3 && BinaryPrimitives.ReadUInt16LittleEndian(packet) == (ushort) SendOp.Extension
                                                  && packet[2] == (byte) ExtensionCommand.Compressed;

    [Test]
    public void AFrameGivesBackItsPackets_AndLaterOnesUseTheHistory() {
        using var compressor = new PacketCompressor();
        var reader = new Reader();
        byte[][] packets = [Packet(SendOp.NpcControl, 60, 1), Packet(SendOp.Stat, 3, 2), Packet(SendOp.LoadCubes, 200_000, 3), Packet(SendOp.UserSync, 2, 4)];
        int[] lengths = new int[2];
        for (int round = 0; round < 3; round++) {
            (byte[] buffer, int length) = compressor.Pack(packets);
            Assert.That(reader.Unpack(buffer.AsSpan(0, length)).Select(Convert.ToHexString), Is.EqualTo(packets.Select(Convert.ToHexString)));

            byte[] move = Packet(SendOp.UserSync, 42, 5 + round);
            for (int i = 0; i < 2; i++) {
                (buffer, lengths[i]) = compressor.Pack([move]);
                Assert.That(reader.Unpack(buffer.AsSpan(0, lengths[i])).Single(), Is.EqualTo(move));
            }
            Assert.That(lengths[1], Is.LessThan(lengths[0]), "the same packet is shorter once the client has seen it");
        }
    }

    [Test]
    public void ATooLongFrameIsNotMade() {
        using var compressor = new PacketCompressor();
        Assert.That(PacketCompressor.Takes(new byte[PacketCompressor.MAX_PLAIN]), Is.False);
        Assert.Throws<ArgumentException>(() => compressor.Pack([new byte[PacketCompressor.MAX_PLAIN]]));
        Assert.Throws<ArgumentException>(() => compressor.Pack([]));
        byte[] longest = Packet(SendOp.LoadCubes, PacketCompressor.MAX_PLAIN - 5, 1);
        Assert.That(PacketCompressor.Takes(longest), Is.True);
        (byte[] buffer, int length) = compressor.Pack([longest]);
        Assert.That(new Reader().Unpack(buffer.AsSpan(0, length)).Single(), Is.EqualTo(longest));
    }

    // Moves to another server carry the token that logs the player in there; the resume's packets its context and keys.
    [Test]
    public void PacketsWithASecretStayOutOfTheStream() {
        Assert.Multiple(() => {
            Assert.That(PacketCompressor.Takes(MigrationPacket.GameToGame(new IPEndPoint(IPAddress.Loopback, 1), 1234, 2000062).ToArray()), Is.False);
            Assert.That(PacketCompressor.Takes(MigrationPacket.GameToLogin(new IPEndPoint(IPAddress.Loopback, 1), 1234).ToArray()), Is.False);
            Assert.That(PacketCompressor.Takes(Packet(SendOp.NewsNotification, 40, 1)), Is.False);
            Assert.That(PacketCompressor.Takes(Packet(SendOp.Reconnect, 40, 1)), Is.False);
            Assert.That(PacketCompressor.Takes(ExtensionPacket.ResumeKey(new byte[64]).ToArray()), Is.False);
            Assert.That(PacketCompressor.Takes(ExtensionPacket.DesignLabScript(1, 1, "return 1")!.ToArray()), Is.True);
            Assert.That(PacketCompressor.Takes(Packet(SendOp.UserSync, 42, 1)), Is.True);
        });
    }

    // The original client, and ours on a server that does not offer it: every packet is its own frame, byte for byte.
    [TestCase(false)]
    [TestCase(true)]
    public void WithoutTheExtension_ThePacketsAreTheRetailOnes(bool otherExtensions) {
        using var link = new Link(otherExtensions ? [ServerExtension.ChannelLoad, ServerExtension.RemoteMotion] : []);
        link.Session.LogIn();
        byte[][] packets = Enumerable.Range(1, 30).Select(i => Packet(SendOp.UserSync, 40 + i, i)).ToArray();
        link.Session.Queue(packets);
        link.Session.Send(packets[0]);
        foreach (byte[] packet in packets.Append(packets[0])) {
            Assert.That(link.Next(), Is.EqualTo(packet));
        }
    }

    [Test]
    public void BeforeTheLogin_ThePacketsArePlain() {
        using var link = new Link(ServerExtension.PacketCompression);
        byte[] packet = Packet(SendOp.UserSync, 200, 1);
        link.Session.Send(packet);
        Assert.That(link.Next(), Is.EqualTo(packet));
        link.Session.LogIn();
        link.Session.Send(packet);
        Assert.That(IsFrame(link.Next()), Is.True);
    }

    // What waits together goes in one frame; a packet with a secret goes between the frames, in its place, and a short
    // one alone goes as it is.
    [Test]
    public void TheOrderStays_AroundPacketsThatStayPlain() {
        using var link = new Link(ServerExtension.PacketCompression);
        link.Session.LogIn();
        byte[] token = MigrationPacket.GameToGame(new IPEndPoint(IPAddress.Loopback, 1), 0x1122334455667788, 2000062).ToArray();
        byte[][] packets = [
            ..Enumerable.Range(1, 40).Select(i => Packet(SendOp.UserSync, 42, i)),
            token,
            ..Enumerable.Range(1, 5).Select(i => Packet(SendOp.Stat, 80, i)),
        ];
        link.Session.Queue(packets[1..]);
        link.Session.Send(packets[0]); // starts the worker

        var reader = new Reader();
        var got = new List<byte[]>();
        int frames = 0, plain = 0;
        while (got.Count < packets.Length) {
            byte[] next = link.Next();
            if (IsFrame(next)) {
                frames++;
                got.AddRange(reader.Unpack(next));
            } else {
                plain++;
                Assert.That(next, Is.EqualTo(token));
                got.Add(next);
            }
        }
        byte[][] expected = [..packets[1..], packets[0]];
        Assert.That(got.Select(Convert.ToHexString), Is.EqualTo(expected.Select(Convert.ToHexString)));
        Assert.That(plain, Is.EqualTo(1));
        Assert.That(frames, Is.InRange(2, 3));

        byte[] small = Packet(SendOp.SyncNumber, 3, 1);
        link.Session.Send(small);
        Assert.That(link.Next(), Is.EqualTo(small));
    }

    // A close waits for the queue: the last packets still arrive.
    [Test]
    public void ADisconnect_StillSendsWhatWaits() {
        using var link = new Link(ServerExtension.PacketCompression);
        link.Session.LogIn();
        byte[][] packets = Enumerable.Range(1, 300).Select(i => Packet(SendOp.Stat, 1000, i)).ToArray();
        link.Session.Queue(packets[1..]);
        link.Session.Send(packets[0]);
        var closing = new Thread(() => link.Session.Disconnect());
        closing.Start();
        var reader = new Reader();
        int got = 0;
        while (got < packets.Length) {
            byte[] frame = link.Next();
            Assert.That(frame.Length, Is.LessThan(PacketCompressor.BATCH_BYTES));
            got += reader.Unpack(frame).Count;
        }
        Assert.That(got, Is.EqualTo(packets.Length));
        closing.Join(5000);
    }

    [Test]
    public void OnlyAGameConnectionOffersIt_AndTheSettingTurnsItOff() {
        var offer = typeof(GameSession).GetProperty("Offer", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var game = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(GameSession));
        GC.SuppressFinalize(game);
        Assert.That(((ExtensionSet) offer.GetValue(game)!).Has(ServerExtension.PacketCompression), Is.True);
        Target.PacketCompression = false;
        Assert.That(((ExtensionSet) offer.GetValue(game)!).Has(ServerExtension.PacketCompression), Is.False);
        Assert.That(ExtensionSet.Implemented.Has(ServerExtension.PacketCompression), Is.False, "what every connection offers, the login's too");
    }
}
