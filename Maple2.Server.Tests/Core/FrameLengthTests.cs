using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using Maple2.PacketLib.Crypto;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Login.Session;
using CoreSession = Maple2.Server.Core.Network.Session;

namespace Maple2.Server.Tests.Core;

// A frame whose header names more bytes than any packet of the client has is refused when its header is read.
public class FrameLengthTests {
    private const int HeaderSize = 6;
    private const uint BlockIv = 23;
    // The client cuts every string it writes at this many characters (COutPacket::WriteString, WriteUnicodeString).
    private const int LongestText = 0xFFFF;

    private sealed class PlainSession(TcpClient client) : CoreSession(client) {
        protected override PatchType Type => PatchType.Ignore;
        public void LogIn() => AccountId = 1;
    }

    private sealed class Peer : IDisposable {
        public readonly CoreSession Session;
        public readonly BlockingCollection<int> Handled = new();
        private readonly TcpClient client = new();
        private readonly MapleCipher.Encryptor cipher;

        public Peer(Func<TcpClient, CoreSession> create) {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            client.Connect(IPAddress.Loopback, ((IPEndPoint) listener.LocalEndpoint).Port);
            Session = create(listener.AcceptTcpClient());
            listener.Stop();
            Session.OnPacket += (_, packet) => Handled.Add(packet.Available);
            Session.Start();

            client.SendTimeout = client.ReceiveTimeout = 10000;
            // The hello: the frame header, the op, the version, then the iv of the client's packets.
            var hello = new byte[HeaderSize + 19];
            client.GetStream().ReadExactly(hello);
            cipher = new MapleCipher.Encryptor(CoreSession.VERSION, BitConverter.ToUInt32(hello, HeaderSize + 6), BlockIv);
        }

        public void Send(ByteWriter packet) {
            ByteWriter frame = cipher.Encrypt(packet);
            Write(frame.Buffer.AsSpan(0, frame.Length));
        }

        // Only the header of a frame.
        public void SendHeader(int length) {
            var header = new byte[HeaderSize];
            BitConverter.TryWriteBytes(header.AsSpan(2), length);
            Write(header);
        }

        public bool Write(ReadOnlySpan<byte> bytes) {
            try {
                client.GetStream().Write(bytes);
                return true;
            } catch (IOException) {
                return false; // closed by the server
            }
        }

        public bool ClosesWithin(int ms) => SpinWait.SpinUntil(() => Session.Closed, ms);

        public void Dispose() {
            client.Dispose();
            Session.Dispose();
        }
    }

    private static Peer Plain(bool loggedIn) => new(client => {
        var session = new PlainSession(client);
        if (loggedIn) {
            session.LogIn();
        }
        return session;
    });

    private static ByteWriter Packet(int length) {
        var writer = new ByteWriter(length);
        writer.WriteBytes(new byte[length]);
        return writer;
    }

    // The header alone closes the connection: nothing has to arrive after it.
    [TestCase(false, 1 << 30)]
    [TestCase(true, 1 << 30)]
    [TestCase(false, int.MaxValue)]
    [TestCase(false, -1)]
    [TestCase(false, 64 * 1024)]
    [TestCase(true, 1024 * 1024)]
    public void AnOverlongFrameIsRefusedByItsHeader(bool loggedIn, int length) {
        using Peer peer = Plain(loggedIn);
        peer.SendHeader(length);
        Assert.That(peer.ClosesWithin(5000), Is.True, "closed on the header");
        Assert.That(peer.Handled, Is.Empty);
    }

    [Test]
    public void AnOverlongFrameAfterAGoodOneIsRefused() {
        using Peer peer = Plain(loggedIn: false);
        peer.Send(Packet(100));
        Assert.That(peer.Handled.TryTake(out int length, 5000), Is.True);
        Assert.That(length, Is.EqualTo(100));
        Assert.That(peer.Session.Closed, Is.False);
        peer.SendHeader(1 << 30);
        Assert.That(peer.ClosesWithin(5000), Is.True);
    }

    // A header that arrives in two parts is judged once it is whole.
    [Test]
    public void AHeaderInTwoPartsIsRefusedOnceItIsWhole() {
        using Peer peer = Plain(loggedIn: false);
        var header = new byte[HeaderSize];
        BitConverter.TryWriteBytes(header.AsSpan(2), 1 << 30);
        peer.Write(header.AsSpan(0, 5));
        Assert.That(peer.ClosesWithin(300), Is.False);
        peer.Write(header.AsSpan(5));
        Assert.That(peer.ClosesWithin(5000), Is.True);
    }

    // The longest texts a client sends before it is logged in: an id (or a passport in its place) and a password.
    [Test]
    public void ALongLoginPasses() {
        using Peer peer = Plain(loggedIn: false);
        ByteWriter login = new ByteWriter();
        login.Write<RecvOp>(RecvOp.ResponseLogin);
        login.WriteByte(1);
        login.WriteUnicodeString(new string('t', 4096));
        login.WriteUnicodeString(new string('p', 1024));
        login.WriteBytes(new byte[64]);
        peer.Send(login);
        Assert.That(peer.Handled.TryTake(out int length, 5000), Is.True);
        Assert.That(length, Is.EqualTo(login.Length));
        Assert.That(peer.Session.Closed, Is.False);
    }

    // The two largest packets of a client in the game: a composed score (title and notes) and a design lab script saved
    // under a name, each with the longest text that fits its length field.
    [Test]
    public void TheLargestPacketsPassAfterTheLogin([Values] bool score) {
        using Peer peer = Plain(loggedIn: true);
        ByteWriter packet = new ByteWriter();
        if (score) {
            packet.Write<RecvOp>(RecvOp.PlayInstrument);
            packet.WriteByte(8);
            packet.WriteLong();
            packet.WriteInt();
            packet.WriteInt();
        } else {
            packet.Write<RecvOp>(RecvOp.Ugd);
            packet.WriteShort(0x21);
            packet.WriteLong();
        }
        // Read back as the server reads it: a title, then a byte length and the bytes.
        packet.Write<ushort>(LongestText);
        packet.WriteBytes(Encoding.Unicode.GetBytes(new string('n', LongestText)));
        packet.Write<ushort>(LongestText);
        packet.WriteBytes(new byte[LongestText]);

        // Sent twice: the second frame is read in step only when the first was taken whole.
        for (int i = 0; i < 2; i++) {
            peer.Send(packet);
            Assert.That(peer.Handled.TryTake(out int length, 10000), Is.True, $"frame {i}");
            Assert.That(length, Is.EqualTo(packet.Length));
        }
        Assert.That(peer.Session.Closed, Is.False);
    }

    // The login session keeps its account in a field of its own.
    [Test]
    public void ALoginSessionTakesLongFramesOnceItHasItsAccount() {
        using Peer peer = new(client => new LoginSession(client, null!) { World = null!, GameStorage = null! });
        peer.Send(Packet(100));
        Assert.That(peer.Handled.TryTake(out _, 5000), Is.True);

        typeof(LoginSession).GetProperty(nameof(LoginSession.AccountId))!.SetValue(peer.Session, 1L);
        peer.Send(Packet(64 * 1024));
        Assert.That(peer.Handled.TryTake(out int length, 5000), Is.True);
        Assert.That(length, Is.EqualTo(64 * 1024));
        // Dispose tells the login server of a session with an account; there is none here.
        typeof(LoginSession).GetProperty(nameof(LoginSession.AccountId))!.SetValue(peer.Session, 0L);
    }

    // What a client that is not logged in can make the server hold, however much it sends.
    [Test]
    public void AnOverlongFrameIsNotBuffered() {
        using Peer peer = Plain(loggedIn: false);
        peer.SendHeader(1 << 30);
        var chunk = new byte[1 << 20];
        long taken = 0;
        var time = Stopwatch.StartNew();
        while (taken < 64 && time.ElapsedMilliseconds < 20000 && peer.Write(chunk)) {
            taken++;
        }
        Assert.That(taken, Is.LessThan(64), "MB taken from a client whose frame is refused");
        Assert.That(peer.ClosesWithin(5000), Is.True);
    }
}
