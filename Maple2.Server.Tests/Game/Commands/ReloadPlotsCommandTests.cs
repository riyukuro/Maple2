using System.Linq;
using System.CommandLine;
using System.CommandLine.IO;
using Grpc.Core;
using Maple2.Server.Game.Commands;

namespace Maple2.Server.Tests.Game.Commands;

// The "debug reload-plots" GM command asks the World server to have every channel load its plots again.
public class ReloadPlotsCommandTests {
    [Test]
    public void AsksTheWorldForEveryMap() {
        var test = new TestGameSession();
        test.Start();
        var console = new TestConsole();

        int result = new DebugCommand(test.Session, null!, null!, null!).Invoke(["reload-plots"], console);

        Assert.That(result, Is.EqualTo(0));
        Assert.That(test.World.PlotUpdates.Single().MapId, Is.EqualTo(-1));
    }

    // A World server that cannot be reached is named in one line. Before, the call's exception and its stack trace were
    // the answer.
    [Test]
    public void WorldDown_SaysSo() {
        var test = new TestGameSession();
        test.Start();
        test.World.PlotUpdateError = new RpcException(new Status(StatusCode.Unavailable, "down"));
        var console = new TestConsole();

        int result = new DebugCommand(test.Session, null!, null!, null!).Invoke(["reload-plots"], console);

        Assert.That(result, Is.EqualTo(1));
        Assert.That(console.Error.ToString()!.Trim(), Is.EqualTo("The World server did not take the reload: Unavailable"));
        Assert.That(console.Out.ToString(), Does.Not.Contain("Requested reload"));
    }
}
