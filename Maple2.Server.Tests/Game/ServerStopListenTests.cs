using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Server.Core.Network;
using Maple2.Server.Game;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game;

// A server that stops takes no new player: one who came in while the others' last saves are written would get no save.
public class ServerStopListenTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    [Test]
    public void AStoppingServer_TakesNoConnection() {
        var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        int port = ((IPEndPoint) free.LocalEndpoint).Port;
        free.Stop();

        var server = (GameServer) RuntimeHelpers.GetUninitializedObject(typeof(GameServer));
        System.Type type = typeof(Server<GameSession>);
        type.GetProperty(nameof(GameServer.Port))!.SetValue(server, (ushort) port);
        type.GetField("Logger", Any)!.SetValue(server, Serilog.Log.Logger);
        using var process = new CancellationTokenSource();
        var listening = (Task) type.GetMethod("ExecuteAsync", Any)!.Invoke(server, [process.Token])!;
        Assert.That(SpinWait.SpinUntil(() => type.GetField("listener", Any)!.GetValue(server) is TcpListener { Server.IsBound: true }, 5000), Is.True);

        server.StopListening();

        Assert.That(listening.Wait(5000), Is.True, "still listening");
        Assert.That(listening.IsCompletedSuccessfully, Is.True);
        using var late = new TcpClient();
        Assert.Throws<SocketException>(() => late.Connect(IPAddress.Loopback, port));
    }
}
