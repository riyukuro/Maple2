using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using Grpc.Core;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Channel.Service;
using Maple2.Server.Tests.Game;
using Maple2.Server.World;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Service;
using Serilog;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;

namespace Maple2.Server.Tests.World;

// A change the World server has made is told to every channel. A channel that does not answer (its server is gone and
// its health check has not run out yet) stops neither the channels after it nor the caller.
public class ChannelDownNoticeTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class FakeChannel : ChannelClient {
        public readonly List<string> Calls = [];
        public bool Down;

        private T Take<T>(string call, T answer) {
            Calls.Add(call);
            return Down ? throw new RpcException(new Status(StatusCode.Unavailable, "down")) : answer;
        }

        public override GameResetResponse GameReset(GameResetRequest request, CallOptions options) => Take($"reset {request.ResetCase}", new GameResetResponse());
        public override GameEventResponse GameEvent(GameEventRequest request, CallOptions options) =>
            Take($"event {request.GameEventCase} {request.Add?.EventId ?? request.Remove.EventId}", new GameEventResponse());
        public override FieldPlotResponse UpdateFieldPlot(FieldPlotRequest request, CallOptions options) => Take($"plot {request.PlotNumber}", new FieldPlotResponse());
        public override AdminResponse Admin(AdminRequest request, CallOptions options) => Take($"{request.RequestCase}", new AdminResponse());
        public override Maple2.Server.Channel.Service.BlackMarketResponse BlackMarket(Maple2.Server.Channel.Service.BlackMarketRequest request, CallOptions options) =>
            Take($"sold {request.PurchaseResponse.SellerId}", new Maple2.Server.Channel.Service.BlackMarketResponse());
        public override DisconnectResponse Disconnect(DisconnectRequest request, CallOptions options) =>
            Take($"disconnect {request.CharacterId}", new DisconnectResponse { Success = true });
        public override ChannelsUpdateResponse UpdateChannels(ChannelsUpdateRequest request, CallOptions options) => new();
    }

    private FakeChannel down = null!;
    private FakeChannel up = null!;
    private ChannelClientLookup channels = null!;
    private ConcurrentDictionary<long, PlayerInfo> players = null!;
    private WorldServer world = null!;
    private WorldService service = null!;

    private static void Set(object target, string name, object value) => target.GetType().GetField(name, Any)!.SetValue(target, value);

    [SetUp]
    public void SetUp() {
        channels = new ChannelClientLookup();
        down = new FakeChannel { Down = true };
        up = new FakeChannel();
        Type channelType = typeof(ChannelClientLookup).GetNestedType("Channel", BindingFlags.NonPublic)!;
        object active = Enum.Parse(typeof(ChannelClientLookup).GetNestedType("ChannelStatus", BindingFlags.NonPublic)!, "Active");
        var entries = (System.Collections.IDictionary) typeof(ChannelClientLookup).GetField("channels", Any)!.GetValue(channels)!;
        foreach ((int id, FakeChannel client) in new[] { (1, down), (2, up) }) {
            entries[id] = Activator.CreateInstance(channelType, Any, null,
                [active, id, false, new IPEndPoint(IPAddress.Loopback, 0), client, null, (ushort) 0, 0], null)!;
        }

        ILogger logger = new LoggerConfiguration().CreateLogger();
        var lookup = (PlayerInfoLookup) RuntimeHelpers.GetUninitializedObject(typeof(PlayerInfoLookup));
        players = new ConcurrentDictionary<long, PlayerInfo>();
        Set(lookup, "cache", players);
        Set(lookup, "channels", channels);
        Set(lookup, "logger", logger);

        world = (WorldServer) RuntimeHelpers.GetUninitializedObject(typeof(WorldServer));
        GC.SuppressFinalize(world);
        Set(world, "<Migrations>k__BackingField", new Maple2.Server.Core.Helpers.MigrationTracker(WorldServer.MigrationLifetime));
        Set(world, "playerInfoLookup", lookup);
        Set(world, "channelClients", channels);
        Set(world, "memoryStringBoards", new ConcurrentDictionary<int, string>());
        Set(world, "noticeMutex", new object());
        Set(world, "logger", logger);

        service = (WorldService) RuntimeHelpers.GetUninitializedObject(typeof(WorldService));
        Set(service, "channelClients", channels);
        Set(service, "playerLookup", lookup);
        Set(service, "worldServer", world);
        Set(service, "logger", logger);
    }

    private void AddPlayer(long id, short channel) {
        players[id] = new PlayerInfo(new CharacterInfo(id, id, $"player{id}", "", "", Gender.Male, Job.Newbie, 1), "", new AchievementInfo(), []) {
            Channel = channel,
        };
    }

    private void AssertBothTold(params string[] calls) {
        Assert.Multiple(() => {
            Assert.That(down.Calls, Is.EqualTo(calls));
            Assert.That(up.Calls, Is.EqualTo(calls));
        });
    }

    [Test]
    public void APlotChange_ReachesTheOtherChannels() {
        service.UpdateFieldPlot(new FieldPlotRequest { MapId = 1, PlotNumber = 7 }, null!).GetAwaiter().GetResult();
        AssertBothTold("plot 7");
    }

    [Test]
    public void ADailyReset_ReachesTheOtherChannels() {
        service.GameReset(new GameResetRequest { Daily = new GameResetRequest.Types.Daily() }).GetAwaiter().GetResult();
        AssertBothTold("reset Daily");
    }

    [TestCase("AddGameEvent", "event Add 5")]
    [TestCase("RemoveGameEvent", "event Remove 5")]
    public void AGameEventsStartAndEnd_ReachTheOtherChannels(string method, string call) {
        typeof(WorldServer).GetMethod(method, Any)!.Invoke(world, [5]);
        AssertBothTold(call);
    }

    [Test]
    public void AStringBoard_ReachesTheOtherChannelsAndNamesTheOneThatFailed() {
        AdminResponse added = service.Admin(new AdminRequest { AddStringBoard = new AdminRequest.Types.AddStringBoard { Message = "Hello" } }, null!).GetAwaiter().GetResult();
        int id = world.GetCustomStringBoards().Single().Key;
        AdminResponse removed = service.Admin(new AdminRequest { RemoveStringBoard = new AdminRequest.Types.RemoveStringBoard { Id = id } }, null!).GetAwaiter().GetResult();
        AssertBothTold("AddStringBoard", "RemoveStringBoard");
        Assert.That(added.Message, Does.Contain("Channel 1 failed: Unavailable"));
        Assert.That(removed.Message, Does.Contain("Channel 1 failed: Unavailable"));
    }

    // The buyer's purchase is done in the World server before the seller is told.
    [Test]
    public void ABlackMarketPurchase_IsAnsweredWhenTheSellersChannelIsDown() {
        AddPlayer(11, 1);
        var market = (BlackMarketLookup) RuntimeHelpers.GetUninitializedObject(typeof(BlackMarketLookup));
        var listings = new ConcurrentDictionary<long, BlackMarketListing>();
        listings[3] = (BlackMarketListing) RuntimeHelpers.GetUninitializedObject(typeof(BlackMarketListing));
        Set(market, "listings", listings);
        Set(market, "gameStorage", new TestGameSession().Storage);
        Set(service, "blackMarketLookup", market);

        Maple2.Server.World.Service.BlackMarketResponse response = service.BlackMarket(new Maple2.Server.World.Service.BlackMarketRequest {
            Purchase = new Maple2.Server.World.Service.BlackMarketRequest.Types.Purchase { ListingId = 3, SellerId = 11 },
        }, null!).GetAwaiter().GetResult();
        Assert.Multiple(() => {
            Assert.That(response.Error, Is.Zero);
            Assert.That(down.Calls, Is.EqualTo(new[] { "sold 11" }));
            Assert.That(listings, Is.Empty);
        });
    }

    // The players of the channel that does not answer keep their records and are not asked for one by one.
    [Test]
    public void DisconnectAll_GoesOnWithTheOtherChannels() {
        AddPlayer(11, 1);
        AddPlayer(12, 1);
        AddPlayer(21, 2);
        AddPlayer(22, 2);
        service.Disconnect(new DisconnectRequest { All = true }, null!).GetAwaiter().GetResult();
        Assert.Multiple(() => {
            Assert.That(down.Calls, Has.Count.EqualTo(1));
            Assert.That(up.Calls, Is.EquivalentTo(new[] { "disconnect 21", "disconnect 22" }));
            Assert.That(players.Values.Where(player => player.Online).Select(player => player.CharacterId), Is.EquivalentTo(new[] { 11L, 12L }));
        });
    }

    // A channel that comes up is told the string boards and then the notice banner: a failed board leaves it up.
    [Test]
    public void AFailedStringBoardReplay_LeavesTheChannelUp() {
        channels.InjectDependencies(world, (PlayerInfoLookup) typeof(WorldServer).GetField("playerInfoLookup", Any)!.GetValue(world)!);
        world.AddCustomStringBoard("Hello");
        var entries = (System.Collections.IDictionary) typeof(ChannelClientLookup).GetField("channels", Any)!.GetValue(channels)!;
        MethodInfo active = typeof(ChannelClientLookup).GetMethod("Active", Any)!;
        Assert.DoesNotThrow(() => active.Invoke(channels, [entries[1]]));
        Assert.That(down.Calls, Is.EqualTo(new[] { "AddStringBoard" }));
    }
}
