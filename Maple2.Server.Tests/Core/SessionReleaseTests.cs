using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using Autofac;
using Autofac.Core;
using Maple2.Database.Storage;
using Maple2.Server.Core.Network;
using Maple2.Server.Game.Session;
using Maple2.Server.Login;
using Maple2.Server.Login.Session;
using Maple2.Server.Tests.Login;
using CoreSession = Maple2.Server.Core.Network.Session;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Tests.Core;

// A session whose connection ended is not kept by the server's container.
public class SessionReleaseTests {
    private const int Connections = 20;

    private sealed class CountedSession(TcpClient tcpClient, List<bool> disposes) : CoreSession(tcpClient) {
        protected override PatchType Type => PatchType.Ignore;

        protected override void Dispose(bool disposing) {
            lock (disposes) disposes.Add(disposing);
            base.Dispose(disposing);
        }
    }

    private static (TcpClient Client, TcpClient Server) Pair() {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpClient();
        client.Connect(IPAddress.Loopback, ((IPEndPoint) listener.LocalEndpoint).Port);
        TcpClient server = listener.AcceptTcpClient();
        listener.Stop();
        return (client, server);
    }

    // Resolved as Server<T> resolves it, started, and ended by the client's close.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference Serve<T>(IContainer container) where T : CoreSession {
        (TcpClient client, TcpClient server) = Pair();
        var session = container.Resolve<IComponentContext>().Resolve<T>(new NamedParameter("tcpClient", server));
        session.Start();
        client.Dispose();
        Assert.That(SpinWait.SpinUntil(() => session.Closed, 10000), Is.True, "closed with its connection");
        return new WeakReference(session);
    }

    private static int Alive(WeakReference[] ended) {
        int alive = ended.Length;
        for (int i = 0; i < 20 && alive > 0; i++) {
            Thread.Sleep(100);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            alive = ended.Count(session => session.IsAlive);
        }
        return alive;
    }

    // The login server's own session, on a real login server.
    [Test]
    public void EndedLoginSessions_AreReleased() {
        var test = new TestLoginSession();
        using var server = new LoginServer(new PacketRouter<LoginSession>([]), new ContainerBuilder().Build(), test.Storage,
            test.Rows.ServerTableMetadata);
        var builder = new ContainerBuilder();
        builder.RegisterSession<LoginSession>();
        builder.RegisterInstance(server).ExternallyOwned();
        builder.RegisterInstance<WorldClient>(test.World).As<WorldClient>();
        builder.RegisterInstance(test.Storage).As<GameStorage>();
        using IContainer container = builder.Build();

        WeakReference[] ended = Enumerable.Range(0, Connections).Select(_ => Serve<LoginSession>(container)).ToArray();

        // The last one may still be on a stack or in a register of a thread that ends.
        Assert.That(Alive(ended), Is.LessThanOrEqualTo(1), $"ended sessions of {Connections} still in memory");
    }

    [Test]
    public void ASessionEndsOnce() {
        var disposes = new List<bool>();
        var builder = new ContainerBuilder();
        builder.RegisterSession<CountedSession>();
        builder.RegisterInstance(disposes);
        using (IContainer container = builder.Build()) {
            Serve<CountedSession>(container);
            // Its own close ended it; the end of the container does not do it again.
        }

        lock (disposes) Assert.That(disposes, Is.EqualTo(new[] { true }));
    }

    [Test]
    public void BothServersSessions_AreTheirOwn() {
        var builder = new ContainerBuilder();
        builder.RegisterSession<LoginSession>();
        builder.RegisterSession<GameSession>();
        using IContainer container = builder.Build();

        foreach (Type type in new[] { typeof(LoginSession), typeof(GameSession) }) {
            Assert.That(container.ComponentRegistry.TryGetRegistration(new TypedService(type), out IComponentRegistration? registration), Is.True);
            Assert.That(registration!.Ownership, Is.EqualTo(InstanceOwnership.ExternallyOwned), type.Name);
        }
    }
}
