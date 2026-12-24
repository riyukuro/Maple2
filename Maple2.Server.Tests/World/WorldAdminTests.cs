using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.World;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Service;
using Serilog;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;
using TimeEventRequest = Maple2.Server.Channel.Service.TimeEventRequest;
using TimeEventResponse = Maple2.Server.Channel.Service.TimeEventResponse;

namespace Maple2.Server.Tests.World;

// The World service's admin call: the maintenance needs a message to start and answers its state, a string board is
// added, listed and removed and told to every channel, and an alert reaches every channel even when one of them is
// down (its failure is told in the answer, not thrown) or hangs. Players in homes and dungeons are on the
// instanced-content channel, which is no channel of the server list: it gets all of it too.
public class WorldAdminTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class FakeChannel : ChannelClient {
        public readonly List<AdminRequest> Admins = [];
        public readonly List<TimeEventRequest> Events = [];
        public StatusCode? Fail;
        // Set: the call is not answered before this is.
        public ManualResetEventSlim? Hang;

        public override TimeEventResponse TimeEvent(TimeEventRequest request, CallOptions options) {
            Events.Add(request);
            return new TimeEventResponse();
        }

        public override AdminResponse Admin(AdminRequest request, CallOptions options) {
            Hang?.Wait(TimeSpan.FromSeconds(30));
            lock (Admins) {
                Admins.Add(request);
            }
            if (Fail is { } code) {
                throw new RpcException(new Status(code, "down"));
            }
            return new AdminResponse();
        }
    }

    private FakeChannel first = null!;
    private FakeChannel second = null!;
    private FakeChannel homes = null!;
    private ChannelClientLookup channels = null!;
    private WorldServer world = null!;
    private WorldService service = null!;

    [SetUp]
    public void SetUp() {
        channels = new ChannelClientLookup();
        first = new FakeChannel();
        second = new FakeChannel();
        homes = new FakeChannel();
        Type channelType = typeof(ChannelClientLookup).GetNestedType("Channel", BindingFlags.NonPublic)!;
        object active = Enum.Parse(typeof(ChannelClientLookup).GetNestedType("ChannelStatus", BindingFlags.NonPublic)!, "Active");
        var entries = (System.Collections.IDictionary) typeof(ChannelClientLookup).GetField("channels", Any)!.GetValue(channels)!;
        int id = 0; // the instanced-content channel's id
        foreach (FakeChannel client in new[] { homes, first, second }) {
            entries[id] = Activator.CreateInstance(channelType, Any, null,
                [active, id, id == 0, new IPEndPoint(IPAddress.Loopback, 0), client, null, (ushort) 0, 0], null)!;
            id++;
        }
        world = (WorldServer) RuntimeHelpers.GetUninitializedObject(typeof(WorldServer));
        GC.SuppressFinalize(world);
        typeof(WorldServer).GetField("noticeMutex", Any)!.SetValue(world, new object());
        typeof(WorldServer).GetField("memoryStringBoards", Any)!.SetValue(world, new ConcurrentDictionary<int, string>());
        service = (WorldService) RuntimeHelpers.GetUninitializedObject(typeof(WorldService));
        typeof(WorldService).GetField("channelClients", Any)!.SetValue(service, channels);
        typeof(WorldService).GetField("worldServer", Any)!.SetValue(service, world);
        typeof(WorldService).GetField("logger", Any)!.SetValue(service, new LoggerConfiguration().CreateLogger());
    }

    private AdminResponse Call(AdminRequest request) => service.Admin(request, null!).GetAwaiter().GetResult();

    private AdminResponse Maintenance(int action, string message = "") =>
        Call(new AdminRequest { Maintenance = new AdminRequest.Types.Maintenance { Action = action, Message = message } });

    [Test]
    public void Maintenance_NeedsAMessageToStartAndEndsOnAction0() {
        Assert.That(Maintenance(1, "  ").Error, Is.EqualTo(1));
        Assert.That(Maintenance(2).Maintenance, Is.Empty);

        Assert.That(Maintenance(1, "Back at noon").Maintenance, Is.EqualTo("Back at noon"));
        Assert.That(Maintenance(2).Maintenance, Is.EqualTo("Back at noon"));
        Assert.That(Maintenance(0).Maintenance, Is.Empty);
    }

    [Test]
    public void Maintenance_AnUnknownActionIsRefused() {
        AdminResponse response = Maintenance(9);
        Assert.That(response.Error, Is.EqualTo(1));
        Assert.That(response.Message, Does.Contain("9"));
    }

    [Test]
    public void AStringBoard_IsAddedToEveryChannelListedAndRemoved() {
        Assert.That(Call(new AdminRequest { AddStringBoard = new AdminRequest.Types.AddStringBoard { Message = "Hello" } }).Message, Is.Empty);
        int id = first.Admins[0].AddStringBoard.Id;
        Assert.That(second.Admins[0].AddStringBoard.Message, Is.EqualTo("Hello"));
        Assert.That(Call(new AdminRequest { ListStringBoard = new AdminRequest.Types.ListStringBoard() }).Message, Does.Contain($"ID: {id}, Message: Hello"));

        Assert.That(Call(new AdminRequest { RemoveStringBoard = new AdminRequest.Types.RemoveStringBoard { Id = id } }).Message, Is.Empty);
        Assert.That(second.Admins[1].RemoveStringBoard.Id, Is.EqualTo(id));
        Assert.That(Call(new AdminRequest { ListStringBoard = new AdminRequest.Types.ListStringBoard() }).Message, Is.Empty);

        Assert.That(Call(new AdminRequest { RemoveStringBoard = new AdminRequest.Types.RemoveStringBoard { Id = id } }).Message, Does.Contain("Failed"));
    }

    [Test]
    public void AnEmptyStringBoard_IsRefusedAndToldToNoChannel() {
        Assert.That(Call(new AdminRequest { AddStringBoard = new AdminRequest.Types.AddStringBoard { Message = "" } }).Message, Does.Contain("Failed"));
        Assert.That(first.Admins, Is.Empty);
    }

    [Test]
    public void AnAlert_ReachesEveryChannelEvenWhenOneIsDown() {
        first.Fail = StatusCode.Unavailable;
        AdminResponse response = Call(new AdminRequest { Alert = new AdminRequest.Types.Alert { Message = "Notice" } });
        Assert.That(second.Admins, Has.Count.EqualTo(1));
        Assert.That(response.Message, Does.Contain("Channel 1 failed: Unavailable"));
    }

    private static IEnumerable<TestCaseData> ForEveryPlayer() {
        yield return new TestCaseData(new AdminRequest { Alert = new AdminRequest.Types.Alert { Message = "Notice" } }).SetArgDisplayNames("alert");
        yield return new TestCaseData(new AdminRequest { AccountBlock = new AdminRequest.Types.AccountBlock { AccountId = 5 } }).SetArgDisplayNames("account block");
        yield return new TestCaseData(new AdminRequest { ShutdownNotice = new AdminRequest.Types.ShutdownNotice { Kind = 3, Message = "Soon" } }).SetArgDisplayNames("shutdown notice");
        yield return new TestCaseData(new AdminRequest { BanWord = new AdminRequest.Types.BanWord() }).SetArgDisplayNames("ban words");
        yield return new TestCaseData(new AdminRequest { AddStringBoard = new AdminRequest.Types.AddStringBoard { Message = "Hello" } }).SetArgDisplayNames("string board");
        yield return new TestCaseData(new AdminRequest { Notice = new AdminRequest.Types.Notice { Kind = NoticeRules.Banner, Action = NoticeRules.Show } }).SetArgDisplayNames("notice banner");
    }

    [TestCaseSource(nameof(ForEveryPlayer))]
    public void WhatEveryPlayerGets_ReachesTheInstancedChannelToo(AdminRequest request) {
        Assert.That(Call(request).Message, Is.Empty);
        foreach (FakeChannel channel in new[] { homes, first, second }) {
            Assert.That(channel.Admins, Has.Count.EqualTo(1));
            Assert.That(channel.Admins[0].RequestCase, Is.EqualTo(request.RequestCase));
        }
    }

    [Test]
    public void ARemovedStringBoard_LeavesTheInstancedChannelToo() {
        Call(new AdminRequest { AddStringBoard = new AdminRequest.Types.AddStringBoard { Message = "Hello" } });
        int id = first.Admins[0].AddStringBoard.Id;
        Call(new AdminRequest { RemoveStringBoard = new AdminRequest.Types.RemoveStringBoard { Id = id } });
        Assert.That(homes.Admins.Select(request => request.RequestCase),
            Is.EqualTo(new[] { AdminRequest.RequestOneofCase.AddStringBoard, AdminRequest.RequestOneofCase.RemoveStringBoard }));
        Assert.That(homes.Admins[1].RemoveStringBoard.Id, Is.EqualTo(id));
    }

    [Test]
    public void AFailedInstancedChannel_IsNamedInTheAnswer() {
        homes.Fail = StatusCode.Unavailable;
        Assert.That(Call(new AdminRequest { BanWord = new AdminRequest.Types.BanWord() }).Message, Is.EqualTo("Instanced channel failed: Unavailable\n"));
        Assert.That(first.Admins, Has.Count.EqualTo(1));
    }

    // Both the ones before and the ones after it in the list have the request while it still hangs.
    [Test]
    public void AChannelThatHangs_HoldsUpNoOther([Values(0, 1)] int hanging) {
        FakeChannel[] all = [homes, first, second];
        using var answer = new ManualResetEventSlim();
        all[hanging].Hang = answer;
        all[hanging].Fail = StatusCode.DeadlineExceeded;
        Task<AdminResponse> call = Task.Run(() => Call(new AdminRequest { BanWord = new AdminRequest.Types.BanWord() }));
        try {
            Assert.That(() => all.Where((_, id) => id != hanging).Select(channel => { lock (channel.Admins) { return channel.Admins.Count; } }),
                Is.EqualTo(new[] { 1, 1 }).After(10000, 20));
            Assert.That(call.IsCompleted, Is.False);
        } finally {
            answer.Set();
        }
        Assert.That(call.GetAwaiter().GetResult().Message, Does.Contain("failed: DeadlineExceeded"));
    }

    // The server list and the traffic know the listed channels only.
    [Test]
    public void TheInstancedChannel_IsNotListedNorCounted() {
        var cache = new ConcurrentDictionary<long, PlayerInfo>();
        for (short channel = 0; channel <= 2; channel++) {
            cache[channel + 1] = new PlayerInfo(new CharacterInfo(channel + 1, channel + 1, "C" + channel, string.Empty, string.Empty, default, default, 1), string.Empty, default, []) { Channel = channel };
        }
        var players = (PlayerInfoLookup) RuntimeHelpers.GetUninitializedObject(typeof(PlayerInfoLookup));
        GC.SuppressFinalize(players);
        typeof(PlayerInfoLookup).GetField("cache", Any)!.SetValue(players, cache);
        typeof(WorldService).GetField("playerLookup", Any)!.SetValue(service, players);
        typeof(WorldServer).GetField("playerInfoLookup", Any)!.SetValue(world, players);
        typeof(WorldServer).GetField("channelClients", Any)!.SetValue(world, channels);

        ChannelsResponse response = service.Channels(new ChannelsRequest(), null!).GetAwaiter().GetResult();
        Assert.Multiple(() => {
            Assert.That(response.Channels, Is.EquivalentTo(new[] { 1, 2 }));
            Assert.That(response.Online, Is.EqualTo(2));
            Assert.That(world.Load(), Is.EqualTo((2, 2)));
        });
    }

    // A field boss: the players there get the rows of the listed channels, the boss does not spawn there.
    [Test]
    public void AFieldBoss_IsAnnouncedOnTheInstancedChannelButNotSpawnedThere() {
        var boss = new WorldBossMetadata(1000, 100, DateTime.MinValue, DateTime.MaxValue, TimeSpan.FromHours(1), TimeSpan.Zero,
            TimeSpan.FromMinutes(5), [2000084], [100], [23000013], 1000, true, false, 1, false, false);
        var manager = new WorldBossManager(boss, 1, 0, 0) { ChannelClients = channels };
        manager.Announce();
        Assert.Multiple(() => {
            Assert.That(homes.Events.Single().AnnounceWorldBoss.NoSpawn, Is.True);
            Assert.That(first.Events.Single().AnnounceWorldBoss.NoSpawn, Is.False);
            Assert.That(homes.Events.Single().AnnounceWorldBoss.Channels, Is.EqualTo(new[] { 1, 2 }));
            Assert.That(manager.AliveChannels.Keys, Is.EquivalentTo(new[] { 1, 2 }));
        });
    }

    [Test]
    public void AnEmptyRequest_AnswersEmpty() {
        Assert.That(Call(new AdminRequest()).Message, Is.Empty);
    }
}
