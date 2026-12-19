using System;
using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Health.V1;
using Maple2.Model.Game;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Helpers;
using Maple2.Server.World.Containers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;

namespace Maple2.Server.Tests.World;

// Two Game servers started together: the first one's channel is pending until its Game server listens, which
// takes some seconds (it loads its data first). The World server's health check of it gets no answer meanwhile.
public class ChannelStartTests {
    [TestCase(true, 0L, true)]
    [TestCase(false, 0L, false)]
    [TestCase(false, ChannelRegisterRules.StartGraceMs - 1, false)]
    [TestCase(false, ChannelRegisterRules.StartGraceMs, true)]
    public void AnUnansweredCheckEndsOnlyAServedOrLateChannel(bool served, long pendingMs, bool expected) {
        Assert.That(ChannelRegisterRules.UnansweredCheckEndsChannel(served, pendingMs), Is.EqualTo(expected));
    }

    // The second Game server gets an id of its own, and the first one keeps its id when it checks its link.
    // The gRPC address is one nothing listens on, so the health checks of channel 1 get no answer.
    [Test]
    public void ASecondGameServerDoesNotTakeAStartingChannel() {
        var lookup = new ChannelClientLookup();
        (_, _, int first) = lookup.FindOrCreateChannelByIp("127.0.0.1", "127.0.0.2", false, "first");
        Assert.That(first, Is.EqualTo(1));

        // The monitor's first check runs at once and fails at once (connection refused).
        Thread.Sleep(1500);

        (ushort secondPort, _, int second) = lookup.FindOrCreateChannelByIp("127.0.0.1", "127.0.0.2", false, "second");
        Assert.That(second, Is.EqualTo(2));
        Assert.That(secondPort, Is.EqualTo(Maple2.Server.Core.Constants.Target.BaseGamePort + 2));

        (_, _, int again, bool known) = lookup.Register("127.0.0.1", "127.0.0.2", false, 1, "first");
        Assert.That((again, known), Is.EqualTo((1, true)));
    }

    [TestCase(null, false, null)]
    [TestCase("", false, null)]
    [TestCase("x", false, null)]
    [TestCase("-1", false, null)]
    [TestCase("3", false, 3)]
    [TestCase("0", false, null)] // 0 is the instanced-content channel
    [TestCase("0", true, 0)]
    [TestCase("2", true, null)]
    public void TheNamedChannelIsAnIdOfTheRightKind(string? value, bool instancedContent, int? expected) {
        Assert.That(ChannelRegisterRules.NamedChannel(value, instancedContent), Is.EqualTo(expected));
    }

    [TestCase(0L, true)]
    [TestCase(ChannelRegisterRules.StartGraceMs, true)]
    [TestCase(ChannelRegisterRules.NamedChannelWaitMs, false)]
    public void AGameServerWaitsForItsNamedIdLongerThanTheStartGrace(long waitedMs, bool expected) {
        Assert.That(ChannelRegisterRules.AskForNamedChannelAgain(waitedMs), Is.EqualTo(expected));
    }

    // A Game server that stopped while it started (it never answered a health check) leaves an entry: once its
    // start grace is over, the next Game server started for that id gets it. Before, the entry stayed (pending
    // past its grace, then inactive with its monitor still running) and the id was refused until the World server
    // restarted.
    [Test]
    public void AGameServerThatStoppedWhileStarting_FreesItsIdAfterTheGrace() {
        var lookup = new ChannelClientLookup { StartGraceMs = 0 };
        Assert.That(lookup.Register("127.0.0.1", "127.0.0.2", false, 3, "stopped").channel, Is.EqualTo(3));

        int channel = -1;
        bool known = true;
        Assert.That(Within(8000, () => {
            (_, _, channel, known) = lookup.Register("127.0.0.1", "127.0.0.2", false, 3, "next");
            return channel == 3;
        }), Is.True);
        Assert.That(known, Is.False);
        // The same id stays the next one's. With a zero grace its own entry ends at its first check as well (nothing
        // listens here), so its next check may register the id again rather than find it known.
        Assert.That(lookup.Register("127.0.0.1", "127.0.0.2", false, 3, "next").channel, Is.EqualTo(3));
    }

    // The entry itself goes: its monitor ends (a Release build ends the monitor of a channel that went inactive;
    // a Debug build keeps it for a Game server that comes back).
    [Test]
    public void AStartingChannelPastItsGrace_IsInactive() {
        var lookup = new ChannelClientLookup { StartGraceMs = 0 };
        lookup.Register("127.0.0.1", "127.0.0.2", false, 4, "stopped");
#if DEBUG
        Assert.That(Within(8000, () => !lookup.TryGetActiveEndpoint(4, out _)), Is.True);
        Assert.That(lookup.ValidChannel(4), Is.True);
#else
        Assert.That(Within(8000, () => !lookup.ValidChannel(4)), Is.True);
#endif
    }

    // A starting channel inside its grace is not taken by a Game server named for its id, nor an inactive one by
    // a Game server on another address.
    [Test]
    public void ANamedIdIsNotTakenFromAStartingChannelOrAnotherAddress() {
        var lookup = new ChannelClientLookup();
        lookup.Register("127.0.0.1", "127.0.0.2", false, 5, "starting");
        Thread.Sleep(1500);
        Assert.That(lookup.Register("127.0.0.1", "127.0.0.2", false, 5, "next").channel, Is.EqualTo(-1));

#if DEBUG
        var late = new ChannelClientLookup { StartGraceMs = 0 };
        late.Register("127.0.0.1", "127.0.0.2", false, 6, "stopped");
        Assert.That(Within(8000, () => !late.TryGetActiveEndpoint(6, out _)), Is.True);
        Assert.That(late.Register("127.0.0.3", "127.0.0.2", false, 6, "elsewhere").channel, Is.EqualTo(-1));
#endif
    }

    // A Game server that is slow to start (longer than the grace) keeps its id while it checks its link: each
    // check of the same Game server starts its grace again. At the scale 1 s = 15 s: grace 120 s, a check at
    // 105 s, still pending at 180 s. Monitor checks run every 5 s in Release (one at 150 s, past the first grace,
    // the next at 225 s, past the second) and every second in Debug.
    [Test]
    public void ASlowGameServerThatChecksItsLink_KeepsItsStartingChannel() {
        var lookup = new ChannelClientLookup { StartGraceMs = 8000 };
        lookup.Register("127.0.0.1", "127.0.0.2", false, 7, "slow");
        Thread.Sleep(7000);
        Assert.That(lookup.Register("127.0.0.1", "127.0.0.2", false, 7, "slow"), Is.EqualTo(((ushort) (Target.BaseGamePort + 7), Target.BaseGrpcChannelPort + 7, 7, true)));
        Thread.Sleep(5000);
        // Pending: present and not inactive.
        Assert.That(lookup.TryGetActiveEndpoint(7, out _), Is.True);
        // Another Game server named for the id is still refused.
        Assert.That(lookup.Register("127.0.0.1", "127.0.0.2", false, 7, "next").channel, Is.EqualTo(-1));
    }

    // The entry of a channel that ends goes in the same step that sets it inactive. Before, it went only when its
    // monitor ended, after the inactive handlers ran: a Game server that took that entry in between (named for its
    // id) was given an id the World server then dropped, with no monitor.
    [Test]
    public async Task AChannelTakenWhileItsInactiveHandlersRun_IsKept() {
        const int id = 47;
        var answer = new FakeHealth();
        await using WebApplication health = await StartHealth(IPAddress.Parse("127.0.0.2"), Target.BaseGrpcChannelPort + id, answer);

        var lookup = new ChannelClientLookup { StartGraceMs = 0 };
        var players = (PlayerInfoLookup) RuntimeHelpers.GetUninitializedObject(typeof(PlayerInfoLookup));
        Set(players, "cache", new ConcurrentDictionary<long, PlayerInfo>());
        Set(players, "channels", lookup);
        Set(players, "logger", new LoggerConfiguration().CreateLogger());
        lookup.InjectDependencies(null!, players);

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        lookup.ChannelInactive += channel => {
            if (channel == id) {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }
        };

        // The first check answers "not serving": past its (zero) grace, the channel ends and its handlers run.
        lookup.Register("127.0.0.1", "127.0.0.2", false, id, "stopped");
        Assert.That(entered.Wait(TimeSpan.FromSeconds(10)), Is.True);
        // The next Game server's checks get no answer for now: its channel stays pending.
        answer.Hold = true;
        Assert.That(lookup.Register("127.0.0.1", "127.0.0.2", false, id, "next").channel, Is.EqualTo(id));
        release.Set();

        await Task.Delay(1500);
        Assert.That(lookup.ValidChannel(id), Is.True);
        Assert.That(lookup.TryGetActiveEndpoint(id, out _), Is.True);
        Assert.That(lookup.Register("127.0.0.1", "127.0.0.2", false, id, "next").known, Is.True);
        answer.Stop();
    }

    private sealed class FakeHealth : Health.HealthBase {
        private readonly TaskCompletionSource stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Hold;

        public void Stop() => stop.TrySetResult();

        public override async Task<HealthCheckResponse> Check(HealthCheckRequest request, ServerCallContext context) {
            if (Hold) {
                await Task.WhenAny(stop.Task, Task.Delay(Timeout.Infinite, context.CancellationToken));
                throw new RpcException(new Status(StatusCode.Unavailable, "stopped"));
            }
            return new HealthCheckResponse { Status = HealthCheckResponse.Types.ServingStatus.NotServing };
        }
    }

    private static async Task<WebApplication> StartHealth(IPAddress address, int port, FakeHealth service) {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options => options.Listen(address, port, listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(service);
        WebApplication app = builder.Build();
        app.MapGrpcService<FakeHealth>();
        await app.StartAsync();
        return app;
    }

    private static void Set(object target, string name, object value) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private static bool Within(int ms, Func<bool> condition) {
        long end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end) {
            if (condition()) {
                return true;
            }
            Thread.Sleep(100);
        }
        return condition();
    }
}
