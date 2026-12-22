using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Maple2.PacketLib.Crypto;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Network;
using CoreSession = Maple2.Server.Core.Network.Session;

namespace Maple2.Server.Tests.Core;

// A client that closes its connection in order (no reset) ends its session at once.
public class ClientCloseTests {
    private const int HeaderSize = 6;
    private const uint BlockIv = 23;

    private sealed class PlainSession(TcpClient client) : CoreSession(client) {
        protected override PatchType Type => PatchType.Ignore;
    }

    private static void WithConnection(Action<TcpClient, CoreSession, MapleCipher.Encryptor> run) {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient { ReceiveTimeout = 10000 };
        client.Connect(IPAddress.Loopback, ((IPEndPoint) listener.LocalEndpoint).Port);
        using var session = new PlainSession(listener.AcceptTcpClient());
        listener.Stop();
        session.Start();

        // The whole hello is read: a close with bytes left to read is a reset.
        var hello = new byte[HeaderSize + 19];
        client.GetStream().ReadExactly(hello);
        while (client.Available > 0) client.GetStream().ReadByte();
        run(client, session, new MapleCipher.Encryptor(CoreSession.VERSION, BitConverter.ToUInt32(hello, HeaderSize + 6), BlockIv));
    }

    private static bool Ends(CoreSession session) => SpinWait.SpinUntil(() => session.Closed, 5000);

    [Test]
    public void AClosedClient_EndsTheSession() {
        WithConnection((client, session, _) => {
            client.Client.Shutdown(SocketShutdown.Send);
            Assert.That(Ends(session), Is.True);
        });
    }

    [Test]
    public void AnOpenClient_KeepsTheSession() {
        WithConnection((_, session, _) => {
            Assert.That(SpinWait.SpinUntil(() => session.Closed, 1000), Is.False);
        });
    }

    [Test]
    public void PacketsBeforeTheClose_AreHandled() {
        WithConnection((client, session, cipher) => {
            const int packets = 50;
            int handled = 0;
            session.OnPacket += (_, _) => {
                Thread.Sleep(5);
                Interlocked.Increment(ref handled);
            };
            for (int i = 0; i < packets; i++) {
                var packet = new ByteWriter(100);
                packet.WriteBytes(new byte[100]);
                ByteWriter frame = cipher.Encrypt(packet);
                client.GetStream().Write(frame.Buffer, 0, frame.Length);
            }
            client.Client.Shutdown(SocketShutdown.Send);

            Assert.That(Ends(session), Is.True);
            Assert.That(handled, Is.EqualTo(packets));
        });
    }

    // Part of a frame at the end is no packet and holds nothing up.
    [Test]
    public void AnUnfinishedFrame_EndsWithTheClient() {
        WithConnection((client, session, _) => {
            client.GetStream().Write(new byte[HeaderSize - 1]);
            client.Client.Shutdown(SocketShutdown.Send);
            Assert.That(Ends(session), Is.True);
        });
    }
}
