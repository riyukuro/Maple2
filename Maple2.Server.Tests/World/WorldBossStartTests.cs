using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using Grpc.Core;
using Maple2.Model.Metadata;
using Maple2.Server.Channel.Service;
using Maple2.Server.World;
using Maple2.Server.World.Containers;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;

namespace Maple2.Server.Tests.World;

// The start of a world boss run on the World server (WorldBossLookup.Start), shared by the schedule and the debug
// command: every channel is told with the run's event id, the channel list and the next spawn; a boss still alive
// from a run before is not started again and nobody is told. The ids are made up.
public class WorldBossStartTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int BossId = 7;

    private sealed class FakeChannel : ChannelClient {
        public readonly List<TimeEventRequest.Types.AnnounceWorldBoss> Announces = [];

        public bool Down;
        public Action? OnAnnounce;

        public override TimeEventResponse TimeEvent(TimeEventRequest request, CallOptions options) {
            if (Down) {
                throw new RpcException(new Status(StatusCode.Unavailable, "down"));
            }
            if (request.AnnounceWorldBoss != null) {
                Announces.Add(request.AnnounceWorldBoss);
                OnAnnounce?.Invoke();
            }
            return new TimeEventResponse();
        }
    }

    private static void AddChannel(ChannelClientLookup lookup, int id, ChannelClient client) {
        Type channelType = typeof(ChannelClientLookup).GetNestedType("Channel", BindingFlags.NonPublic)!;
        object channel = Activator.CreateInstance(channelType, Any, null,
            [Enum.Parse(typeof(ChannelClientLookup).GetNestedType("ChannelStatus", BindingFlags.NonPublic)!, "Active"), id, false, new IPEndPoint(IPAddress.Loopback, 0), client, null, (ushort) 0, 0], null)!;
        var channels = (System.Collections.IDictionary) typeof(ChannelClientLookup).GetField("channels", Any)!.GetValue(lookup)!;
        channels[id] = channel;
    }

    private static WorldBossMetadata Boss() => new(BossId, 100, DateTime.MinValue, DateTime.MaxValue, TimeSpan.FromHours(1),
        TimeSpan.Zero, TimeSpan.FromMinutes(15), [2000001], [1], [23000094], 0, true, false, 0f, false, false);

    [Test]
    public void Start_TellsEveryChannel_WithTheRunsEventAndNextSpawn() {
        var channels = new ChannelClientLookup();
        var first = new FakeChannel();
        var second = new FakeChannel();
        AddChannel(channels, 1, first);
        AddChannel(channels, 2, second);
        var lookup = new WorldBossLookup(channels);

        Assert.That(lookup.Start(Boss(), 1_800_000_000, 5_000, 1_800_003_600, out int eventId), Is.True);

        Assert.That(eventId, Is.Not.Zero);
        foreach (FakeChannel channel in new[] { first, second }) {
            Assert.That(channel.Announces, Has.Count.EqualTo(1));
            TimeEventRequest.Types.AnnounceWorldBoss announce = channel.Announces[0];
            Assert.Multiple(() => {
                Assert.That(announce.MetadataId, Is.EqualTo(BossId));
                Assert.That(announce.EventId, Is.EqualTo(eventId));
                Assert.That(announce.NextSpawnTimestamp, Is.EqualTo(1_800_003_600));
                Assert.That(announce.Channels, Is.EqualTo(new[] { 1, 2 }));
                Assert.That(announce.NoSpawn, Is.False);
            });
        }
        Assert.That(lookup.TryGet(BossId, out WorldBossManager? manager), Is.True);
        Assert.That(manager!.Boss.SpawnTimestamp, Is.EqualTo(1_800_000_000));
        Assert.That(manager.AliveChannels.Keys.OrderBy(c => c), Is.EqualTo(new[] { 1, 2 }));
    }

    [Test]
    public void Start_WhileTheBossIsAlive_IsRefusedAndNobodyIsTold() {
        var channels = new ChannelClientLookup();
        var first = new FakeChannel();
        AddChannel(channels, 1, first);
        var lookup = new WorldBossLookup(channels);
        lookup.Start(Boss(), 1_800_000_000, 5_000, 0, out int eventId);

        Assert.That(lookup.Start(Boss(), 1_800_000_100, 6_000, 0, out int again), Is.False);

        Assert.That(again, Is.Zero);
        Assert.That(first.Announces, Has.Count.EqualTo(1));
        Assert.That(lookup.TryGet(BossId, out WorldBossManager? manager) && manager.Boss.Id == eventId, Is.True);
    }

    // At the end of the LifeTime a boss that is being fought stays: its channel keeps the mark on the world map until it
    // says that the boss is gone. Before, the run left the list at the close.
    [Test]
    public void Close_ListsTheRunUntilTheLastChannelsBossIsGone() {
        var channels = new ChannelClientLookup();
        AddChannel(channels, 1, new FakeChannel());
        AddChannel(channels, 2, new FakeChannel());
        var lookup = new WorldBossLookup(channels);
        lookup.Start(Boss(), 1_800_000_000, 5_000, 0, out int run);

        lookup.RemoveChannel(BossId, run, 1);
        lookup.Close(BossId);

        Assert.That(lookup.GetAll().Single().AliveChannels.Keys, Is.EqualTo(new[] { 2 }));
        lookup.RemoveChannel(BossId, run, 2);
        Assert.That(lookup.GetAll(), Is.Empty);
    }

    // Killed on every channel before the close: nothing is left to list.
    [Test]
    public void Close_WithNoBossLeft_EndsTheRun() {
        var channels = new ChannelClientLookup();
        AddChannel(channels, 1, new FakeChannel());
        var lookup = new WorldBossLookup(channels);
        lookup.Start(Boss(), 1_800_000_000, 5_000, 0, out int run);
        lookup.RemoveChannel(BossId, run, 1);
        Assert.That(lookup.TryGet(BossId, out WorldBossManager? _), Is.True, "the run goes on until its close");

        lookup.Close(BossId);

        Assert.That(lookup.GetAll(), Is.Empty);
    }

    // A channel that is down at the close cannot say that its boss is gone.
    [TestCase(true)]
    [TestCase(false)]
    public void Close_AChannelThatIsDownIsNotListed(bool answers) {
        var channels = new ChannelClientLookup();
        var channel = new FakeChannel();
        AddChannel(channels, 1, channel);
        var lookup = new WorldBossLookup(channels);
        lookup.Start(Boss(), 1_800_000_000, 5_000, 0, out int _);
        if (answers) {
            ((System.Collections.IDictionary) typeof(ChannelClientLookup).GetField("channels", Any)!.GetValue(channels)!).Clear();
        } else {
            channel.Down = true;
        }

        lookup.Close(BossId);

        Assert.That(lookup.GetAll(), Is.Empty);
    }

    private static void Stop(ChannelClientLookup channels, int channel) =>
        ((Action<int>?) typeof(ChannelClientLookup).GetField("ChannelInactive", Any)!.GetValue(channels))?.Invoke(channel);

    // A channel that stops takes its boss along, during the run and after its close. Before, it stayed on the world map
    // until the close, or until the boss's next run.
    [Test]
    public void AChannelThatStops_LeavesTheRun() {
        var channels = new ChannelClientLookup();
        AddChannel(channels, 1, new FakeChannel());
        AddChannel(channels, 2, new FakeChannel());
        var lookup = new WorldBossLookup(channels);
        lookup.Start(Boss(), 1_800_000_000, 5_000, 0, out int _);

        Stop(channels, 2);
        Assert.That(lookup.GetAll().Single().AliveChannels.Keys, Is.EqualTo(new[] { 1 }));

        lookup.Close(BossId);
        Assert.That(lookup.GetAll().Single().AliveChannels.Keys, Is.EqualTo(new[] { 1 }), "its boss is still fought");
        Stop(channels, 1);
        Assert.That(lookup.GetAll(), Is.Empty);
    }

    // Every channel stopped during the run: the run itself goes on until its close.
    [Test]
    public void EveryChannelStops_TheRunLastsUntilItsClose() {
        var channels = new ChannelClientLookup();
        AddChannel(channels, 1, new FakeChannel());
        var lookup = new WorldBossLookup(channels);
        lookup.Start(Boss(), 1_800_000_000, 5_000, 0, out int _);

        Stop(channels, 1);

        Assert.That(lookup.GetAll().Single().AliveChannels, Is.Empty);
        Assert.That(lookup.Start(Boss(), 1_800_000_100, 6_000, 0, out int _), Is.False);
    }

    // Word that the boss of the run before is gone can come after the next run was announced.
    [Test]
    public void WordOfTheRunBefore_KeepsTheChannelOnTheNextRun() {
        var channels = new ChannelClientLookup();
        AddChannel(channels, 1, new FakeChannel());
        var lookup = new WorldBossLookup(channels);
        lookup.Start(Boss(), 1_800_000_000, 5_000, 0, out int first);
        lookup.Close(BossId);
        lookup.Start(Boss(), 1_800_003_600, 6_000, 0, out int second);

        lookup.RemoveChannel(BossId, first, 1);
        Assert.That(lookup.GetAll().Single().AliveChannels.Keys, Is.EqualTo(new[] { 1 }));

        lookup.RemoveChannel(BossId, second, 1);
        Assert.That(lookup.GetAll().Single().AliveChannels, Is.Empty);
    }

    // The channel's word can come before the World's own call to it has returned.
    [Test]
    public void ABossGoneDuringTheAnnounce_IsNotListed() {
        var channels = new ChannelClientLookup();
        var channel = new FakeChannel();
        AddChannel(channels, 1, channel);
        var lookup = new WorldBossLookup(channels);
        channel.OnAnnounce = () => lookup.RemoveChannel(BossId, channel.Announces[0].EventId, 1);

        lookup.Start(Boss(), 1_800_000_000, 5_000, 0, out int _);

        Assert.That(lookup.GetAll().Single().AliveChannels, Is.Empty);
    }

    // A channel that cannot be told of the run has no boss.
    [Test]
    public void AChannelThatIsDownAtTheAnnounce_IsNotListed() {
        var channels = new ChannelClientLookup();
        AddChannel(channels, 1, new FakeChannel { Down = true });
        AddChannel(channels, 2, new FakeChannel());
        var lookup = new WorldBossLookup(channels);

        lookup.Start(Boss(), 1_800_000_000, 5_000, 0, out int _);

        Assert.That(lookup.GetAll().Single().AliveChannels.Keys, Is.EqualTo(new[] { 2 }));
    }

    // A boss still fought from the run before does not hold the next run up.
    [Test]
    public void Start_AfterAClosedRunThatIsStillListed_IsANewRun() {
        var channels = new ChannelClientLookup();
        AddChannel(channels, 1, new FakeChannel());
        var lookup = new WorldBossLookup(channels);
        lookup.Start(Boss(), 1_800_000_000, 5_000, 0, out int first);
        lookup.Close(BossId);

        Assert.That(lookup.Start(Boss(), 1_800_003_600, 6_000, 0, out int second), Is.True);

        Assert.That(second, Is.Not.EqualTo(first));
        WorldBossManager run = lookup.GetAll().Single();
        Assert.That((run.Boss.Id, run.Closed), Is.EqualTo((second, false)));
    }

    // A boss started out of its schedule tells the players the schedule's next run, never the current time.
    [Test]
    public void NextRunTimestamp_IsTheScheduledRunAfterNow() {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Local);
        TimeSpan cycle = TimeSpan.FromHours(1);
        DateTime end = start.AddHours(23).AddMinutes(30);
        Assert.Multiple(() => {
            Assert.That(TimeEventRules.NextRunTimestamp(start, cycle, end, start.AddMinutes(10)),
                Is.EqualTo(new DateTimeOffset(start.AddHours(1)).ToUnixTimeSeconds()));
            // On a run's exact time the next run is the one after.
            Assert.That(TimeEventRules.NextRunTimestamp(start, cycle, end, start.AddHours(2)),
                Is.EqualTo(new DateTimeOffset(start.AddHours(3)).ToUnixTimeSeconds()));
            Assert.That(TimeEventRules.NextRunTimestamp(start, cycle, end, end.AddMinutes(-10)), Is.Zero);
            Assert.That(TimeEventRules.NextRunTimestamp(start, TimeSpan.Zero, end, start), Is.Zero);
        });
    }
}
