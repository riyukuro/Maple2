using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Tests.Login;
using CoreSession = Maple2.Server.Core.Network.Session;

namespace Maple2.Server.Tests.Core;

// The connections a server takes.
[NonParallelizable]
public class ConnectionLimitTests {
    private sealed class PlainSession(TcpClient client) : CoreSession(client) {
        protected override PatchType Type => PatchType.Ignore;
    }

    private sealed class PlainServer(ushort port, IComponentContext context, TestLoginSession test)
        : Server<PlainSession>(port, new PacketRouter<PlainSession>([]), context, test.Rows.ServerTableMetadata) {
        public readonly List<PlainSession> Sessions = [];

        public override void OnConnected(PlainSession session) { }
        public override void OnDisconnected(PlainSession session) { }

        protected override void AddSession(PlainSession session) {
            lock (Sessions) Sessions.Add(session);
            session.Start();
        }

        public PlainSession Last() {
            lock (Sessions) return Sessions[^1];
        }
    }

    // A running server on a free port.
    private sealed class Host : IDisposable {
        private readonly IContainer container;
        private readonly int port;
        private readonly List<TcpClient> clients = [];
        public readonly PlainServer Server;
        // Makes the session of the next connections.
        public Func<TcpClient, PlainSession> Create = client => new PlainSession(client);

        public Host() {
            var builder = new ContainerBuilder();
            builder.Register((_, parameters) => Create(parameters.Named<TcpClient>("tcpClient"))).As<PlainSession>().ExternallyOwned();
            container = builder.Build();

            var free = new TcpListener(IPAddress.Loopback, 0);
            free.Start();
            port = ((IPEndPoint) free.LocalEndpoint).Port;
            free.Stop();

            Server = new PlainServer((ushort) port, container, new TestLoginSession());
            Server.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        public TcpClient Connect() {
            var client = new TcpClient { ReceiveTimeout = 10000 };
            clients.Add(client);
            // The start of the server does not wait for its listener.
            Assert.That(SpinWait.SpinUntil(() => {
                try {
                    client.Connect(Target.BindAddress, port);
                    return true;
                } catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused) {
                    return false;
                }
            }, 10000), Is.True, "the server listens");
            return client;
        }

        // Connects and reads the first byte of the hello. False for a connection the server closed instead.
        public bool Served(out TcpClient client) {
            client = Connect();
            return ReadsHello(client);
        }

        public void Dispose() {
            foreach (TcpClient client in clients) client.Dispose();
            lock (Server.Sessions) {
                foreach (PlainSession session in Server.Sessions) session.Dispose();
            }
            Server.Dispose();
            container.Dispose();
        }
    }

    private static bool ReadsHello(TcpClient client) {
        try {
            return client.GetStream().ReadByte() >= 0;
        } catch (IOException) {
            return false;
        }
    }

    [Test]
    public void AFailedConnection_EndsAlone() {
        using var host = new Host();
        Func<TcpClient, PlainSession> create = host.Create;
        host.Create = _ => throw new InvalidOperationException("the client is gone");
        Assert.That(host.Served(out _), Is.False);

        host.Create = create;
        Assert.That(host.Served(out _), Is.True, "the next connection");
    }

    private static Thread? Worker(CoreSession session) {
        FieldInfo field = typeof(CoreSession).GetField("sendWorkerThread", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (Thread?) field.GetValue(session);
    }

    [Test]
    public void AnIdleConnection_HasNoSendThread() {
        using var host = new Host();
        Assert.That(host.Served(out _), Is.True);
        Assert.That(Worker(host.Server.Last()), Is.Null);
    }

    // The thread is made by the first packet; what was sent before the close still arrives.
    [Test]
    public void PacketsBeforeAClose_Arrive() {
        using var host = new Host();
        TcpClient client = host.Connect();
        const int header = 6;
        const int packets = 50;
        client.GetStream().ReadExactly(new byte[header]);
        PlainSession session = null!;
        Assert.That(SpinWait.SpinUntil(() => {
            lock (host.Server.Sessions) return (session = host.Server.Sessions.LastOrDefault()!) != null;
        }, 5000), Is.True);

        // From several threads at once: one thread sends them all.
        Parallel.For(0, packets, _ => session.Send(new byte[100]));
        session.Disconnect();

        long received = 0;
        var buffer = new byte[4096];
        for (int read; (read = client.GetStream().Read(buffer)) > 0;) received += read;
        Assert.That(received, Is.GreaterThanOrEqualTo(packets * (header + 100)));
    }
}
