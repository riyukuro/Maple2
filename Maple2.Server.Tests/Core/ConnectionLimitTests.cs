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

// The connections a server takes: their number, the time they have to log in, and one that fails.
[NonParallelizable]
public class ConnectionLimitTests {
    // The defaults of MAX_WAITING_PER_IP and MAX_CONNECTIONS_PER_IP.
    private const int Waiting = 20;
    private const int PerAddress = 200;

    private sealed class PlainSession(TcpClient client) : CoreSession(client) {
        protected override PatchType Type => PatchType.Ignore;
        public void LogIn() => AccountId = 1;
        public object Gate => InlineGate;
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

        // Connects and reads the first byte of the hello. False for a connection the server closed instead; one closed
        // before the connect returned fails the connect itself.
        public bool Served(out TcpClient client) {
            try {
                client = Connect();
            } catch (SocketException ex) when (ex.SocketErrorCode is SocketError.Shutdown or SocketError.ConnectionReset) {
                client = clients[^1];
                return false;
            }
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

    // By name, so that the test also runs on a server without the setting.
    private static FieldInfo? Setting(string name) => typeof(Target).GetField(name, BindingFlags.Public | BindingFlags.Static);

    private static void With(string name, object value, Action run) {
        FieldInfo? field = Setting(name);
        object? before = field?.GetValue(null);
        field?.SetValue(null, value);
        try {
            run();
        } finally {
            field?.SetValue(null, before);
        }
    }

    private static bool Ends(PlainSession session, int ms) => SpinWait.SpinUntil(() => session.Closed, ms);

    [Test]
    public void OneAddress_HasALimitOfConnectionsWithoutALogin() {
        using var host = new Host();
        for (int i = 0; i < Waiting; i++) {
            Assert.That(host.Served(out _), Is.True, $"connection {i + 1}");
        }

        Assert.That(host.Served(out _), Is.False, "one more");
    }

    // A small packet does not wait for the client's acknowledgement of the one before (Game and Login server take their
    // connections here).
    [Test]
    public void AConnection_SendsSmallPacketsAtOnce() {
        using var host = new Host();
        TcpClient? taken = null;
        host.Create = client => new PlainSession(taken = client);
        Assert.That(host.Served(out _), Is.True);
        Assert.That(taken!.NoDelay, Is.True);
    }

    [Test]
    public void ALoginOrAnEnd_MakesRoom() {
        using var host = new Host();
        var clients = new List<TcpClient>();
        for (int i = 0; i < Waiting; i++) {
            Assert.That(host.Served(out TcpClient client), Is.True);
            clients.Add(client);
        }

        host.Server.Last().LogIn();
        Assert.That(host.Served(out _), Is.True, "after a login");

        PlainSession first;
        lock (host.Server.Sessions) first = host.Server.Sessions[0];
        clients[0].Dispose();
        Assert.That(Ends(first, 10000), Is.True);
        Thread.Sleep(100); // Closed is set at the start of the end, the count goes down at its end
        Assert.That(host.Served(out _), Is.True, "after a connection ended");
        Assert.That(host.Served(out _), Is.False, "full again");
    }

    [Test]
    public void OneAddress_HasALimitOfConnections() {
        using var host = new Host();
        for (int i = 0; i < PerAddress; i++) {
            Assert.That(host.Served(out _), Is.True, $"connection {i + 1}");
            host.Server.Last().LogIn();
        }

        Assert.That(host.Served(out _), Is.False, "one more");
    }

    [Test]
    public void TheServer_HasALimitOfConnections() {
        With("MaxConnections", 3, () => {
            using var host = new Host();
            for (int i = 0; i < 3; i++) {
                Assert.That(host.Served(out _), Is.True);
            }
            Assert.That(host.Served(out _), Is.False);
        });
    }

    [Test]
    public void ZeroIsNoLimit() {
        With("MaxConnections", 0, () => With("MaxConnectionsPerIp", 0, () => With("MaxWaitingPerIp", 0, () => {
            using var host = new Host();
            for (int i = 0; i < Waiting + 5; i++) {
                Assert.That(host.Served(out _), Is.True);
            }
        })));
    }

    [TestCase(null, ExpectedResult = 30)]
    [TestCase("-1", ExpectedResult = 30)]
    [TestCase("0", ExpectedResult = 0)]
    [TestCase("45", ExpectedResult = 45)]
    [TestCase("2147483647", ExpectedResult = 86400)] // a timer would refuse it, and with it every connection
    public int TheLoginWait_FitsATimer(string? setting) => (int) Target.ParseLoginWait(setting).TotalSeconds;

    [Test]
    public void AConnectionWithoutALogin_IsClosed() {
        With("LoginWait", TimeSpan.FromMilliseconds(500), () => {
            using var host = new Host();
            Assert.That(host.Served(out _), Is.True);
            Assert.That(Ends(host.Server.Last(), 5000), Is.True);
        });
    }

    [Test]
    public void ALoggedInConnection_IsNotTimed() {
        With("LoginWait", TimeSpan.FromMilliseconds(500), () => {
            using var host = new Host();
            Assert.That(host.Served(out _), Is.True);
            host.Server.Last().LogIn();
            Assert.That(Ends(host.Server.Last(), 2500), Is.False);
        });
    }

    // The login is a handler that may take long (it ends the account's other session first).
    [Test]
    public void ALoginBeingAnswered_IsWaitedFor() {
        With("LoginWait", TimeSpan.FromMilliseconds(500), () => {
            using var host = new Host();
            Assert.That(host.Served(out _), Is.True);
            PlainSession session = host.Server.Last();
            lock (session.Gate) {
                Assert.That(Ends(session, 2500), Is.False, "while the handler runs");
                session.LogIn();
            }
            Assert.That(Ends(session, 2500), Is.False, "after it");
        });
    }

    // A login that is refused leaves the connection without an account.
    [Test]
    public void ARefusedLogin_IsClosedAfterItsHandler() {
        With("LoginWait", TimeSpan.FromMilliseconds(500), () => {
            using var host = new Host();
            Assert.That(host.Served(out _), Is.True);
            PlainSession session = host.Server.Last();
            lock (session.Gate) {
                Assert.That(Ends(session, 1500), Is.False, "while the handler runs");
            }
            Assert.That(Ends(session, 5000), Is.True, "after it");
        });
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
