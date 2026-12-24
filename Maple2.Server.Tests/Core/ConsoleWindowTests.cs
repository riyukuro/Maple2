using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Maple2.Server.Core.Helpers;
using Microsoft.Extensions.Hosting;

namespace Maple2.Server.Tests.Core;

// Windows ends the process when the close handler returns: the host is told to stop first, then the handler waits.
public class ConsoleWindowTests {
    [Test]
    public void ACloseStopsTheHost_AndThenWaits() {
        var steps = new List<string>();
        var context = new PosixSignalContext(PosixSignal.SIGHUP);
        ConsoleWindow.Close(context, new Lifetime(steps), () => steps.Add("wait"));
        Assert.That(context.Cancel, Is.True);
        Assert.That(steps, Is.EqualTo(new[] { "stop", "wait" }));
    }

    private sealed class Lifetime(List<string> steps) : IHostApplicationLifetime {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => steps.Add("stop");
    }
}
