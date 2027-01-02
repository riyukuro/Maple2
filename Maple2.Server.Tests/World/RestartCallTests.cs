using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Google.Protobuf;
using Grpc.Core;
using Maple2.Database.Storage;
using Maple2.Model.Game;
using Maple2.Server.Core.Network;
using Maple2.Server.World;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Restart;
using Maple2.Server.World.Service;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Serilog;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;

namespace Maple2.Server.Tests.World;

// The restart command's call to the World: what it takes, what every channel is told (the instanced-content channel
// too), and what a channel that comes up is told.
public class RestartCallTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class FakeChannel : ChannelClient {
        public readonly List<RestartState> States = [];
        public bool Down;

        public override AdminResponse Admin(AdminRequest request, CallOptions options) {
            if (Down) {
                throw new RpcException(new Status(StatusCode.Unavailable, "down"));
            }
            lock (States) {
                States.Add(request.RestartState);
            }
            return new AdminResponse();
        }
    }

    private FakeChannel[] channels = null!;
    private HandClock clock = null!;
    private HandStore store = null!;
    private RestartPlans plans = null!;
    private WorldServer world = null!;
    private WorldService service = null!;

    [SetUp]
    public void SetUp() {
        channels = [new FakeChannel(), new FakeChannel(), new FakeChannel()];
        var lookup = new ChannelClientLookup();
        Type channelType = typeof(ChannelClientLookup).GetNestedType("Channel", BindingFlags.NonPublic)!;
        object active = Enum.Parse(typeof(ChannelClientLookup).GetNestedType("ChannelStatus", BindingFlags.NonPublic)!, "Active");
        var entries = (IDictionary) typeof(ChannelClientLookup).GetField("channels", Any)!.GetValue(lookup)!;
        for (int id = 0; id < channels.Length; id++) {
            entries[id] = Activator.CreateInstance(channelType, Any, null,
                [active, id, id == 0, new IPEndPoint(IPAddress.Loopback, 0), channels[id], null, (ushort) 0, 0], null)!;
        }
        clock = new HandClock();
        store = new HandStore();
        plans = new RestartPlans(store, clock);
        var players = (PlayerInfoLookup) RuntimeHelpers.GetUninitializedObject(typeof(PlayerInfoLookup));
        GC.SuppressFinalize(players);
        typeof(PlayerInfoLookup).GetField("cache", Any)!.SetValue(players, new ConcurrentDictionary<long, PlayerInfo>());
        DbContextOptions options = new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var storage = new GameStorage(options, null!, null!, null!, null!, null!, null!, NullLogger<GameStorage>.Instance, null!);
        ILogger logger = new LoggerConfiguration().CreateLogger();
        world = (WorldServer) RuntimeHelpers.GetUninitializedObject(typeof(WorldServer));
        GC.SuppressFinalize(world);
        foreach ((string field, object value) in new (string, object)[] {
                     ("channelClients", lookup), ("playerInfoLookup", players), ("restarts", plans), ("logger", logger), ("gameStorage", storage), ("tokenSource", new CancellationTokenSource()),
                 }) {
            typeof(WorldServer).GetField(field, Any)!.SetValue(world, value);
        }
        service = (WorldService) RuntimeHelpers.GetUninitializedObject(typeof(WorldService));
        typeof(WorldService).GetField("channelClients", Any)!.SetValue(service, lookup);
        typeof(WorldService).GetField("worldServer", Any)!.SetValue(service, world);
        typeof(WorldService).GetField("logger", Any)!.SetValue(service, logger);
        plans.Due += plan => typeof(WorldServer).GetMethod("RestartNow", Any)!.Invoke(world, [plan]);
        plans.Over += () => typeof(WorldServer).GetMethod("RestartOver", Any)!.Invoke(world, []);
    }

    [TearDown]
    public void TearDown() => plans.Dispose();

    private AdminResponse Call(int action, int minutes = 0, int down = 10, string reason = "") => service.Admin(new AdminRequest {
        RequesterId = 5,
        Restart = new AdminRequest.Types.Restart { Action = action, Minutes = minutes, DownMinutes = down, Reason = reason },
    }, null!).GetAwaiter().GetResult();

    [Test]
    public void ARestart_IsToldToEveryChannel_MovedAndTakenBack() {
        AdminResponse set = Call(1, 30, 15, " Update ");
        AdminResponse moved = Call(1, 60, 5, "Longer update");
        AdminResponse status = Call(2);
        AdminResponse ended = Call(0);

        Assert.Multiple(() => {
            Assert.That((set.Error, set.Message), Is.EqualTo((0, "")));
            Assert.That(set.Restart.Due, Is.EqualTo((clock.GetUtcNow() + TimeSpan.FromMinutes(30)).ToUnixTimeMilliseconds()));
            Assert.That((set.Restart.DownSeconds, set.Restart.Reason, set.Restart.Now, set.Restart.SpreadSeconds), Is.EqualTo((900, "Update", false, 5)));
            Assert.That(moved.Restart.PlanId, Is.EqualTo(set.Restart.PlanId), "the notes go on");
            Assert.That(status.Restart, Is.EqualTo(moved.Restart));
            Assert.That(ended.Restart.PlanId, Is.Empty);
            foreach (FakeChannel channel in channels) {
                Assert.That(channel.States, Is.EqualTo(new[] { set.Restart, moved.Restart, new RestartState() }));
            }
        });
    }

    [TestCase(1, 0, 10, "x")]
    [TestCase(1, 5, 0, "x")]
    [TestCase(1, 5, 10, "  ")]
    [TestCase(1, 5, 10, "two\nlines")]
    [TestCase(1, 5, 10, "turned \u202E round")]
    [TestCase(9, 5, 10, "x")]
    public void AWrongRequest_ChangesNothing(int action, int minutes, int down, string reason) {
        AdminResponse response = Call(action, minutes, down, reason);

        Assert.Multiple(() => {
            Assert.That(response.Error, Is.EqualTo(1));
            Assert.That(response.Message, Is.Not.Empty);
            Assert.That(channels.SelectMany(channel => channel.States), Is.Empty);
            Assert.That(store.Calls, Is.Zero);
        });
    }

    [TestCase(200, 0)]
    [TestCase(201, 1)]
    public void AReason_HasAtMostTwoHundredCharacters(int length, int error) {
        Assert.That(Call(1, 5, 10, new string('x', length)).Error, Is.EqualTo(error));
    }

    [Test]
    public void TakingBackNoRestart_TellsNobody() {
        Assert.That(Call(0).Error, Is.Zero);
        Assert.That(channels.SelectMany(channel => channel.States), Is.Empty);
    }

    [Test]
    public void AChannelThatIsDown_AndAStoreThatFails_AreNamedInTheAnswer() {
        channels[1].Down = true;
        store.Fails = true;

        AdminResponse response = Call(1, 30, 10, "Update");

        Assert.Multiple(() => {
            Assert.That(response.Error, Is.Zero, "the restart stands");
            Assert.That(response.Message, Does.Contain("Channel 1").And.Contain("stored"));
            Assert.That(channels[2].States, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void AtItsTime_EveryChannelIsToldToSendItsPlayersAway() {
        Call(1, 30, 10, "Update");
        clock.Advance(TimeSpan.FromMinutes(30));

        foreach (FakeChannel channel in channels) {
            Assert.That((channel.States[^1].Now, channel.States[^1].Stop, channel.States[^1].Reason), Is.EqualTo((true, false, "Update")));
        }
        Assert.That(((ILoginGate) world).Maintenance, Is.EqualTo("Update"), "nobody logs in any more");
        Assert.That(Call(2).Restart.Now, Is.True);
        Call(0);
        Assert.That(((ILoginGate) world).Maintenance, Is.Null);
    }

    // A channel that comes up, or comes back: the restart as it is, also that its time came while the channel was lost,
    // and "none", which a channel that knew of none does not pass on.
    [Test]
    public void AChannelThatComesUp_IsTold() {
        Assert.That(world.RestartReplay(), Is.EqualTo(new RestartState()));
        Call(1, 30, 10, "Update");
        Assert.That((world.RestartReplay().Reason, world.RestartReplay().Now), Is.EqualTo(("Update", false)));
        clock.Advance(TimeSpan.FromMinutes(30));
        Assert.That((world.RestartReplay().Reason, world.RestartReplay().Now, world.RestartReplay().Stop), Is.EqualTo(("Update", true, false)));
        Call(0);
        Assert.That(world.RestartReplay(), Is.EqualTo(new RestartState()));
    }

    // Nobody restarted the server: the login opens by itself, and the channels take players again.
    [Test]
    public void ARestartThatDoesNotCome_IsTakenBackOnEveryChannel() {
        Call(1, 30, 10, "Update");
        clock.Advance(TimeSpan.FromMinutes(40) + RestartPlans.Late);

        Assert.That(((ILoginGate) world).Maintenance, Is.Null);
        foreach (FakeChannel channel in channels) {
            Assert.That(channel.States[^1], Is.EqualTo(new RestartState()));
        }
    }

    [Test]
    public void ANote_IsGivenForTheAnnouncedRestartOnly() {
        using var client = new Returner();
        ReturnNoteRequest Ask(ByteString plan) => new() { PlanId = plan, AccountId = 77, ClientKey = ByteString.CopyFrom(client.PublicKey) };

        Assert.That(service.ReturnNote(Ask(ByteString.CopyFrom(new byte[16])), null!).Result.Note, Is.Empty);
        ByteString plan = Call(1, 30, 10, "Update").Restart.PlanId;
        ReturnNoteResponse note = service.ReturnNote(Ask(plan), null!).Result;
        Assert.That((note.Note.Length, note.ServerKey.Length), Is.EqualTo((ReturnProof.NOTE_SIZE, ReturnProof.KEY_SIZE)));
    }

    [TestCase(0, 5)]
    [TestCase(300, 6)]
    [TestCase(10_000, 200)]
    [TestCase(1_000_000, 600)]
    public void TheReturn_IsSpreadByTheNumberOfPlayers(int online, int seconds) {
        Assert.That(WorldServer.Spread(online), Is.EqualTo(seconds));
    }
}
