using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using Grpc.Core;
using Maple2.Server.Core.Rates;
using Maple2.Server.World;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Rates;
using Maple2.Server.World.Service;
using Serilog;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;

namespace Maple2.Server.Tests.World;

// The World's one call for the rates, which the command and the client's window both use: what it answers, and what
// each channel is told.
public class RatesCallTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class FakeChannel : ChannelClient {
        public readonly List<RatesState> Told = [];
        public bool Down;

        public override AdminResponse Admin(AdminRequest request, CallOptions options) {
            if (Down) {
                throw new RpcException(new Status(StatusCode.Unavailable, "down"));
            }
            lock (Told) {
                Told.Add(request.RatesState);
            }
            return new AdminResponse();
        }
    }

    private sealed class Store : IRatesStore {
        public bool Fails;

        public string? Load() => null;

        void IRatesStore.Store(string? rates) {
            if (Fails) {
                throw new InvalidOperationException("no database");
            }
        }
    }

    private FakeChannel[] channels = null!;
    private Store store = null!;
    private ServerRates rates = null!;
    private WorldServer world = null!;
    private WorldService service = null!;

    [SetUp]
    public void SetUp() {
        var lookup = new ChannelClientLookup();
        channels = [new FakeChannel(), new FakeChannel()];
        Type channelType = typeof(ChannelClientLookup).GetNestedType("Channel", BindingFlags.NonPublic)!;
        object active = Enum.Parse(typeof(ChannelClientLookup).GetNestedType("ChannelStatus", BindingFlags.NonPublic)!, "Active");
        var entries = (System.Collections.IDictionary) typeof(ChannelClientLookup).GetField("channels", Any)!.GetValue(lookup)!;
        for (int id = 0; id < channels.Length; id++) {
            entries[id] = Activator.CreateInstance(channelType, Any, null,
                [active, id, id == 0, new IPEndPoint(IPAddress.Loopback, 0), channels[id], null, (ushort) 0, 0], null)!;
        }
        ILogger logger = new LoggerConfiguration().CreateLogger();
        world = (WorldServer) RuntimeHelpers.GetUninitializedObject(typeof(WorldServer));
        GC.SuppressFinalize(world);
        typeof(WorldServer).GetField("channelClients", Any)!.SetValue(world, lookup);
        typeof(WorldServer).GetField("logger", Any)!.SetValue(world, logger);
        typeof(WorldServer).GetField("ratesMutex", Any)!.SetValue(world, new object());
        store = new Store();
        rates = new ServerRates(store);
        service = (WorldService) RuntimeHelpers.GetUninitializedObject(typeof(WorldService));
        typeof(WorldService).GetField("channelClients", Any)!.SetValue(service, lookup);
        typeof(WorldService).GetField("worldServer", Any)!.SetValue(service, world);
        typeof(WorldService).GetField("logger", Any)!.SetValue(service, logger);
    }

    [TearDown]
    public void TearDown() => rates.Dispose();

    private AdminResponse Call(int action, RateSet numbers = default, long start = 0, long end = 0) =>
        service.Admin(new AdminRequest {
            RequesterId = 5,
            Rates = new AdminRequest.Types.Rates { Action = action, Numbers = RatesWire.Numbers(numbers), Start = start, End = end },
        }, null!).GetAwaiter().GetResult();

    [Test]
    public void AChange_ReachesEveryChannel_AndIsAnswered() {
        world.UseRates(rates);
        AdminResponse response = Call(1, new RateSet(200, 0, 0, 150));
        var expected = new RatePlan(new RateSet(200, 100, 100, 150), null);
        Assert.That((response.Error, response.Message), Is.EqualTo((0, "")));
        Assert.That(RatesWire.Plan(response.Rates), Is.EqualTo(expected));
        foreach (FakeChannel channel in channels) {
            Assert.That(RatesWire.Plan(channel.Told.Single()), Is.EqualTo(expected));
            Assert.That(channel.Told[0].Now, Is.EqualTo(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).Within(60_000));
        }

        // The same again and the status tell no channel.
        Call(1, new RateSet(200, 0, 0, 0));
        Assert.That(RatesWire.Plan(Call(0).Rates), Is.EqualTo(expected));
        Assert.That(channels[0].Told, Has.Count.EqualTo(1));
        Assert.That(RatesWire.Plan(world.RatesReplay()), Is.EqualTo(expected));

        Assert.That(RatesWire.Plan(Call(4).Rates), Is.EqualTo(RatePlan.One));
        Assert.That(RatesWire.Plan(channels[1].Told[1]), Is.EqualTo(RatePlan.One));
    }

    [Test]
    public void AnEvent_IsPlannedAndTakenBack() {
        world.UseRates(rates);
        long start = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        RatePlan planned = RatesWire.Plan(Call(2, new RateSet(300, 0, 0, 0), start, start + 3600).Rates);
        Assert.That(planned, Is.EqualTo(new RatePlan(RateSet.One, new RateEvent(new RateSet(300, 100, 100, 100),
            DateTimeOffset.FromUnixTimeSeconds(start), DateTimeOffset.FromUnixTimeSeconds(start + 3600)))));
        Assert.That(RatesWire.Plan(channels[1].Told.Single()), Is.EqualTo(planned));
        Assert.That(RatesWire.Plan(Call(3).Rates), Is.EqualTo(RatePlan.One));
        Assert.That(channels[1].Told, Has.Count.EqualTo(2));
    }

    [Test]
    public void ARefusedOrUnknownRequest_ChangesAndTellsNothing() {
        world.UseRates(rates);
        Assert.That((Call(1, new RateSet(5, 0, 0, 0)).Error, Call(2, new RateSet(200, 0, 0, 0)).Error, Call(9).Error, Call(-1).Error), Is.EqualTo((1, 1, 1, 1)));
        Assert.That(Call(1, new RateSet(5, 0, 0, 0)).Message, Is.EqualTo("The monster exp rate is 0.1x to 100x."));
        Assert.That(RatesWire.Plan(Call(9).Rates), Is.EqualTo(RatePlan.One));
        Assert.That(channels.SelectMany(channel => channel.Told), Is.Empty);
    }

    [Test]
    public void AChannelThatIsDown_AndAStoreThatFails_AreSaid() {
        world.UseRates(rates);
        channels[0].Down = true;
        store.Fails = true;
        AdminResponse response = Call(1, new RateSet(200, 0, 0, 0));
        Assert.That(response.Error, Is.Zero);
        Assert.That(response.Message, Is.EqualTo("Channel 0 was not told.\nThe rates could not be stored: they are lost when the World stops.\n"));
        Assert.That(channels[1].Told, Has.Count.EqualTo(1));
    }

    [Test]
    public void BeforeTheWorldIsReady_EveryRateIsOneTimes() {
        Assert.That(Call(1, new RateSet(200, 0, 0, 0)).Error, Is.EqualTo(1));
        Assert.That(RatesWire.Plan(world.RatesReplay()), Is.EqualTo(RatePlan.One));
    }

    // The Login server asks the World for the channels: the answer names the rates only while one is set or planned.
    [Test]
    public void TheChannelsAnswer_HasTheRatesOnlyWhenTheyAreNotOne() {
        var players = (PlayerInfoLookup) RuntimeHelpers.GetUninitializedObject(typeof(PlayerInfoLookup));
        GC.SuppressFinalize(players);
        FieldInfo cache = typeof(PlayerInfoLookup).GetField("cache", Any)!;
        cache.SetValue(players, Activator.CreateInstance(cache.FieldType));
        typeof(WorldService).GetField("playerLookup", Any)!.SetValue(service, players);
        ChannelsResponse Ask() => service.Channels(new ChannelsRequest(), null!).GetAwaiter().GetResult();

        Assert.That(Ask().Rates, Is.Null);
        world.UseRates(rates);
        Assert.That(Ask().Rates, Is.Null);
        Call(1, new RateSet(200, 0, 0, 0));
        Assert.That(RatesWire.Plan(Ask().Rates), Is.EqualTo(new RatePlan(new RateSet(200, 100, 100, 100), null)));
        Call(4);
        Assert.That(Ask().Rates, Is.Null);
    }
}
