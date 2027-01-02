using System;
using System.Collections.Concurrent;
using System.Linq;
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
using Maple2.Server.Core.Network;
using Maple2.Server.World;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Restart;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;

namespace Maple2.Server.Tests.World;

// Two Game servers started together: the first one's channel is pending until its Game server listens, which
// takes some seconds (it loads its data first). The World server's health check of it gets no answer meanwhile.
public class ChannelStartTests {
    [TestCase(true, 1, 0L, false)]
    [TestCase(true, ChannelRegisterRules.FailedChecksToEnd - 1, ChannelRegisterRules.StartGraceMs, false)]
    [TestCase(true, ChannelRegisterRules.FailedChecksToEnd, 0L, true)]
    [TestCase(false, 0, 0L, false)]
    [TestCase(false, 0, ChannelRegisterRules.StartGraceMs - 1, false)]
    [TestCase(false, 0, ChannelRegisterRules.StartGraceMs, true)]
    public void UnansweredChecksEndAServedOrLateChannel(bool served, int failedChecks, long pendingMs, bool expected) {
        Assert.That(ChannelRegisterRules.UnansweredCheckEndsChannel(served, failedChecks, pendingMs), Is.EqualTo(expected));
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
    // id) was given an id the World server then dropped, with no monitor. Both ways a channel ends: its Game server
    // answers "not serving", or it served and then stopped answering (a killed Game server: connection refused).
    [TestCase(Answer.NotServing)]
    [TestCase(Answer.ServingThenGone)]
    public async Task AChannelTakenWhileItsInactiveHandlersRun_IsKept(Answer mode) {
        const int id = 47;
        var answer = new FakeHealth { Mode = mode };
        string grpcIp = RunAddress();
        await using WebApplication health = await StartHealth(IPAddress.Parse(grpcIp), Target.BaseGrpcChannelPort + id, answer);
        ChannelClientLookup lookup = Lookup(0);

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        lookup.ChannelInactive += channel => {
            if (channel == id) {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }
        };

        // The checks end the channel (past its zero grace, or after it served) and its handlers run.
        lookup.Register("127.0.0.1", grpcIp, false, id, "stopped");
        Assert.That(entered.Wait(TimeSpan.FromSeconds(20)), Is.True);
        // The next Game server's checks get no answer for now: its channel stays pending.
        answer.Hold = true;
        Assert.That(lookup.Register("127.0.0.1", grpcIp, false, id, "next").channel, Is.EqualTo(id));
        release.Set();

        await Task.Delay(1500);
        Assert.That(lookup.ValidChannel(id), Is.True);
        Assert.That(lookup.TryGetActiveEndpoint(id, out _), Is.True);
        Assert.That(lookup.Register("127.0.0.1", grpcIp, false, id, "next").known, Is.True);
        answer.Stop();
    }

    // A Game server with a GRPC_SECRET answers the World server's health checks only with the same one.
    [TestCase("one secret", true)]
    [TestCase("", false)]
    public async Task TheHealthChecksCarryTheSecret(string secret, bool answered) {
        const int id = 49;
        var answer = new FakeHealth { Mode = Answer.NotServing };
        string grpcIp = RunAddress();
        await using WebApplication health = await StartHealth(IPAddress.Parse(grpcIp), Target.BaseGrpcChannelPort + id, answer, "one secret");
        var lookup = new ChannelClientLookup { GrpcSecret = secret };

        lookup.Register("127.0.0.1", grpcIp, false, id, "game");
        Assert.That(Within(answered ? 10_000 : 3000, () => answer.Checks > 0), Is.EqualTo(answered));
    }

#if !DEBUG
    // A channel whose Game server stopped while it started ends at its grace, and its monitor ends with it. A monitor
    // left running would check the dead address for good, and set its dropped entry active once the next Game server
    // for that id listens there (sending that Game server the channel list and replays a second time).
    // Release only: a Debug World keeps the entry with its monitor running.
    [Test]
    public async Task AChannelPastItsGrace_StopsBeingChecked() {
        const int id = 48;
        var answer = new FakeHealth { Mode = Answer.Gone };
        string grpcIp = RunAddress();
        await using WebApplication health = await StartHealth(IPAddress.Parse(grpcIp), Target.BaseGrpcChannelPort + id, answer);
        ChannelClientLookup lookup = Lookup(0);

        lookup.Register("127.0.0.1", grpcIp, false, id, "dead");
        Assert.That(Within(10_000, () => !lookup.ValidChannel(id)), Is.True);
        int checks = answer.Checks;
        Assert.That(checks, Is.GreaterThan(0));
        // Two monitor intervals (5 s in Release).
        await Task.Delay(11_000);
        Assert.That(answer.Checks, Is.EqualTo(checks));
    }
#endif

    // A channel that misses one or two checks and answers the next stays active: its players are not set offline and
    // its rooms are kept. The count starts again at each answer. Before, one missed check took the channel out.
    [Test]
    public async Task AChannelThatMissesTwoChecks_StaysActive() {
        const int id = 49;
        var answer = new FakeHealth { Mode = Answer.TwoOfThreeMissed };
        string grpcIp = RunAddress();
        await using WebApplication health = await StartHealth(IPAddress.Parse(grpcIp), Target.BaseGrpcChannelPort + id, answer);
        ChannelClientLookup lookup = Lookup(ChannelRegisterRules.StartGraceMs);
        int ended = 0;
        lookup.ChannelInactive += _ => Interlocked.Increment(ref ended);

        lookup.Register("127.0.0.1", grpcIp, false, id, "busy");
        // Served, missed twice, served, missed twice, served: four misses in all.
        Assert.That(Within(60_000, () => answer.Checks >= 7 || Volatile.Read(ref ended) > 0), Is.True);
        Assert.That(Volatile.Read(ref ended), Is.EqualTo(0));
        Assert.That(lookup.Keys, Is.EqualTo(new[] { id }));
    }

    // A Game server that is really gone is out at the third missed check, which come sooner than the usual ones.
    [Test]
    public async Task AChannelThatIsGone_EndsAtTheThirdMissedCheck() {
        const int id = 50;
        var answer = new FakeHealth { Mode = Answer.ServingThenGone };
        string grpcIp = RunAddress();
        await using WebApplication health = await StartHealth(IPAddress.Parse(grpcIp), Target.BaseGrpcChannelPort + id, answer);
        ChannelClientLookup lookup = Lookup(ChannelRegisterRules.StartGraceMs);
        int checksAtEnd = 0;
        lookup.ChannelInactive += _ => Interlocked.CompareExchange(ref checksAtEnd, answer.Checks, 0);

        lookup.Register("127.0.0.1", grpcIp, false, id, "gone");
        Assert.That(Within(20_000, () => Volatile.Read(ref checksAtEnd) > 0), Is.True);
        Assert.That(checksAtEnd, Is.EqualTo(1 + ChannelRegisterRules.FailedChecksToEnd));
        Assert.That(lookup.Keys, Is.Empty);
    }

    // The World server's calls to a channel carry a deadline (gRPC sends it as the grpc-timeout header) also when the
    // call sets none: before, a channel that hung held each of them for good. A room, a reset and a kick get longer.
    [Test]
    public async Task CallsToAChannel_HaveADeadline() {
        const int id = 51;
        var answer = new FakeHealth { Mode = Answer.Serving };
        var timeouts = new ConcurrentDictionary<string, string>();
        string grpcIp = RunAddress();
        await using WebApplication health = await StartHealth(IPAddress.Parse(grpcIp), Target.BaseGrpcChannelPort + id, answer, onRequest: context =>
            timeouts[context.Request.Path.Value!.Split('/')[^1]] = context.Request.Headers["grpc-timeout"].ToString());
        ChannelClientLookup lookup = Lookup(ChannelRegisterRules.StartGraceMs);
        lookup.Register("127.0.0.1", grpcIp, false, id, "asked");
        Assert.That(Within(20_000, () => lookup.Keys.Any()), Is.True);
        Assert.That(lookup.TryGetClient(id, out Maple2.Server.Channel.Service.Channel.ChannelClient? client), Is.True);

        // Nothing serves these here: each is refused at once (Unimplemented).
        Assert.Throws<RpcException>(() => client!.Chat(new ChatRequest()));
        Assert.Throws<RpcException>(() => client!.Field(new FieldRequest()));
        Assert.Throws<RpcException>(() => client!.Disconnect(new DisconnectRequest()));
        Assert.ThrowsAsync<RpcException>(async () => await client!.UpdatePlayerAsync(new PlayerUpdateRequest()));
        Assert.Throws<RpcException>(() => client!.Guild(new Maple2.Server.Channel.Service.GuildRequest(), deadline: DateTime.UtcNow.AddSeconds(100)));

        Assert.Multiple(() => {
            Assert.That(Seconds(timeouts["Chat"]), Is.InRange(1, 3));
            Assert.That(Seconds(timeouts["UpdatePlayer"]), Is.InRange(1, 3));
            Assert.That(Seconds(timeouts["Field"]), Is.InRange(5, 10));
            Assert.That(Seconds(timeouts["Disconnect"]), Is.InRange(250, 300));
            Assert.That(Seconds(timeouts["Guild"]), Is.InRange(60, 100), "a call's own deadline is kept");
        });
    }

    // The grpc-timeout header: up to 8 digits and a unit. No header: no deadline.
    private static double Seconds(string timeout) => timeout.Length == 0 ? double.PositiveInfinity
        : long.Parse(timeout[..^1]) * timeout[^1] switch { 'H' => 3600, 'M' => 60, 'S' => 1, 'm' => 1e-3, 'u' => 1e-6, _ => 1e-9 };

    public enum Answer { Serving, NotServing, ServingThenGone, Gone, TwoOfThreeMissed }

    // A gRPC address of this run: two test runs on one host (each binds the id's port) do not collide.
    private static string RunAddress() => $"127.{Random.Shared.Next(1, 255)}.{Random.Shared.Next(0, 256)}.{Random.Shared.Next(2, 255)}";

    private static ChannelClientLookup Lookup(long startGraceMs) {
        var lookup = new ChannelClientLookup { StartGraceMs = startGraceMs };
        var players = (PlayerInfoLookup) RuntimeHelpers.GetUninitializedObject(typeof(PlayerInfoLookup));
        Set(players, "cache", new ConcurrentDictionary<long, PlayerInfo>());
        Set(players, "channels", lookup);
        Set(players, "logger", new LoggerConfiguration().CreateLogger());
        // A channel that becomes active is sent the string boards, the notice banner state and the planned restart.
        var world = (WorldServer) RuntimeHelpers.GetUninitializedObject(typeof(WorldServer));
        Set(world, "memoryStringBoards", new ConcurrentDictionary<int, string>());
        Set(world, "noticeMutex", new object());
        Set(world, "restarts", new RestartPlans(new HandStore()));
        lookup.InjectDependencies(world, players);
        return lookup;
    }

    private sealed class FakeHealth : Health.HealthBase {
        private readonly TaskCompletionSource stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int checks;
        public Answer Mode;
        public volatile bool Hold;

        public int Checks => Volatile.Read(ref checks);

        public void Stop() => stop.TrySetResult();

        public override async Task<HealthCheckResponse> Check(HealthCheckRequest request, ServerCallContext context) {
            int n = Interlocked.Increment(ref checks);
            if (Hold) {
                await Task.WhenAny(stop.Task, Task.Delay(Timeout.Infinite, context.CancellationToken));
                throw new RpcException(new Status(StatusCode.Unavailable, "stopped"));
            }
            return Mode switch {
                Answer.Serving => new HealthCheckResponse { Status = HealthCheckResponse.Types.ServingStatus.Serving },
                Answer.NotServing => new HealthCheckResponse { Status = HealthCheckResponse.Types.ServingStatus.NotServing },
                Answer.TwoOfThreeMissed when n % 3 == 1 => new HealthCheckResponse { Status = HealthCheckResponse.Types.ServingStatus.Serving },
                Answer.ServingThenGone when n == 1 => new HealthCheckResponse { Status = HealthCheckResponse.Types.ServingStatus.Serving },
                _ => throw new RpcException(new Status(StatusCode.Unavailable, "gone")),
            };
        }
    }

    private static async Task<WebApplication> StartHealth(IPAddress address, int port, FakeHealth service, string secret = "",
        Action<HttpContext>? onRequest = null) {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options => options.Listen(address, port, listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc(options => GrpcSecret.Check(options, secret));
        builder.Services.AddSingleton(service);
        WebApplication app = builder.Build();
        app.Use((context, next) => {
            onRequest?.Invoke(context);
            return next(context);
        });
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
