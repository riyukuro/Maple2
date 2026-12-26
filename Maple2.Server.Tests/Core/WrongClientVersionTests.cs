using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Maple2.Tools;
using Maple2.PacketLib.Crypto;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using CoreSession = Maple2.Server.Core.Network.Session;

namespace Maple2.Server.Tests.Core;

// A client of the other version (a Korean one on a global server, or the other way round) at a login or game server:
// its connection ends before any of its packets is handled, by the cipher or by the version it names.
public class WrongClientVersionTests {
    private const int HeaderSize = 6;
    private static readonly uint OwnIv = CoreSession.VERSION == 2525 ? 23u : 12u;
    private static readonly uint OtherIv = CoreSession.VERSION == 2525 ? 12u : 23u;
    private static readonly uint Other = CoreSession.VERSION == 2525 ? 12u : 2525u;

    private sealed class HelloSession(TcpClient client) : CoreSession(client) {
        protected override PatchType Type => PatchType.Ignore;
    }

    private sealed class HelloHandler : Maple2.Server.Core.PacketHandlers.ResponseVersionHandler<CoreSession>;

    // Sends the hello in the cipher given, then an op behind it; the ops the session handled.
    private static (bool Ended, int Later) Send(uint cipherVersion, uint blockIv, uint version) {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient { ReceiveTimeout = 10000 };
        client.Connect(IPAddress.Loopback, ((IPEndPoint) listener.LocalEndpoint).Port);
        using var session = new HelloSession(listener.AcceptTcpClient());
        listener.Stop();
        int later = 0;
        var handler = new HelloHandler();
        session.OnPacket += (_, reader) => {
            if (reader.Read<RecvOp>() == RecvOp.ResponseVersion) handler.Handle(session, reader);
            else Interlocked.Increment(ref later);
        };
        session.Start();

        var hello = new byte[HeaderSize + 19];
        client.GetStream().ReadExactly(hello);
        var cipher = new MapleCipher.Encryptor(cipherVersion, BitConverter.ToUInt32(hello, HeaderSize + 6), blockIv);
        var answer = new ByteWriter(16);
        answer.Write<RecvOp>(RecvOp.ResponseVersion);
        answer.Write<uint>(version);
        answer.WriteShort(47);
        answer.WriteShort(ClientVersion.IsGms2 ? (short) 2 : (short) 0);
        var next = new ByteWriter(16);
        next.Write<RecvOp>(RecvOp.ResponseHeartbeat);
        next.WriteLong();
        try {
            foreach (ByteWriter packet in new[] { answer, next }) {
                ByteWriter frame = cipher.Encrypt(packet);
                client.GetStream().Write(frame.Buffer, 0, frame.Length);
            }
        } catch (System.IO.IOException) { } // closed between the two
        bool ended = SpinWait.SpinUntil(() => session.Closed || later > 0, 5000) && session.Closed;
        return (ended, later);
    }

    [Test]
    public void TheOwnClient_IsServed() {
        Assert.That(Send(CoreSession.VERSION, OwnIv, CoreSession.VERSION), Is.EqualTo((false, 1)));
    }

    [Test]
    public void TheOtherClientsCipher_EndsTheSession() {
        Assert.That(Send(Other, OtherIv, Other), Is.EqualTo((true, 0)));
    }

    [Test]
    public void TheOtherVersionInTheOwnCipher_EndsTheSession() {
        Assert.That(Send(CoreSession.VERSION, OwnIv, Other), Is.EqualTo((true, 0)));
    }
}
