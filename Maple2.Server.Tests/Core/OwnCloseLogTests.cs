using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Maple2.Server.Core.Network;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using CoreSession = Maple2.Server.Core.Network.Session;

namespace Maple2.Server.Tests.Core;

// A connection the server closes itself ends its own waiting receive. The system names that differently (error 995 on
// Windows, 125 on Linux); on either it is expected: one Debug line at most, and no stack trace.
[NonParallelizable] // Log.Logger is process wide
public class OwnCloseLogTests {
    private sealed class PlainSession(TcpClient client) : CoreSession(client) {
        protected override PatchType Type => PatchType.Ignore;
    }

    private sealed class Sink : ILogEventSink {
        private readonly List<LogEvent> events = [];
        public void Emit(LogEvent logEvent) {
            lock (events) events.Add(logEvent);
        }
        public List<LogEvent> Events {
            get {
                lock (events) return events.ToList();
            }
        }
    }

    private ILogger before = null!;
    private Sink log = null!;

    [SetUp]
    public void SetUp() {
        before = Log.Logger;
        log = new Sink();
        Log.Logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(log).CreateLogger();
    }

    [TearDown]
    public void TearDown() {
        Log.Logger = before;
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AConnectionTheServerCloses_LeavesNoStackTrace(bool reset) {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient { ReceiveTimeout = 10000 };
        client.Connect(IPAddress.Loopback, ((IPEndPoint) listener.LocalEndpoint).Port);
        using var session = new PlainSession(listener.AcceptTcpClient());
        listener.Stop();
        session.Start();
        client.GetStream().ReadExactly(new byte[25]); // the hello: the session now waits for the client
        Thread.Sleep(200);

        if (reset) {
            session.Cut();
        } else {
            session.Disconnect();
        }

        Assert.That(SpinWait.SpinUntil(() => session.Closed, 5000), Is.True);
        Assert.That(SpinWait.SpinUntil(() => Receive().Count > 0, 5000), Is.True, "the end of the receive leaves its line");
        Thread.Sleep(200);
        Assert.That(log.Events.Where(line => line.Exception != null).Select(line => line.RenderMessage() + " " + line.Exception), Is.Empty);
        Assert.That(Receive(), Has.Count.EqualTo(1));
        Assert.That(Receive()[0].Level, Is.EqualTo(LogEventLevel.Debug));
    }

    private List<LogEvent> Receive() => log.Events
        .Where(line => line.MessageTemplate.Text.StartsWith("Socket closed during receive") || line.MessageTemplate.Text.StartsWith("WriteRecvPipe"))
        .ToList();
}
