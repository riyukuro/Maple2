using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Caching;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Channel.Service;
using Maple2.Server.Tests.Game;
using Maple2.Server.World;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Service;
using Maple2.Tools.Scheduler;

namespace Maple2.Server.Tests.World;

// The plot expiry check runs by itself: each one queues the next, once, whatever this one ran into.
public class PlotCheckScheduleTests {
    private const int MapId = 99000112;
    private const long Owner = 7_400_000_000_010;
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private TestGameSession test = null!;
    private EventQueue scheduler = null!;
    private WorldServer world = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        var cost = new UgcMapGroup.Cost(0, 0, 0);
        var limits = new UgcMapGroup.Limits(0, 0, 0, 0, 0, 0);
        var ugcMaps = (LRUCache<int, UgcMapMetadata>) typeof(MapMetadataStorage).GetField("UgcCache", Any)!.GetValue(test.MapMetadata)!;
        ugcMaps.AddReplace(MapId, new UgcMapMetadata(MapId, new Dictionary<int, UgcMapGroup> {
            [1] = new(1, 0, 0, cost, cost, limits),
            [2] = new(2, 0, 0, cost, cost, limits),
        }));
        scheduler = new EventQueue(Serilog.Log.Logger);
        world = (WorldServer) RuntimeHelpers.GetUninitializedObject(typeof(WorldServer));
        GC.SuppressFinalize(world);
        Set("gameStorage", test.Storage);
        Set("channelClients", new ChannelClientLookup());
        Set("serverTableMetadata", test.ServerTableMetadata);
        Set("itemMetadata", typeof(GameStorage).GetField("itemMetadata", Any)!.GetValue(test.Storage)!);
        Set("scheduler", scheduler);
        Set("logger", Serilog.Log.ForContext<WorldServer>());
    }

    private void Set(string name, object? value) => typeof(WorldServer).GetField(name, Any)!.SetValue(world, value);

    private void AddPlot(long owner, int number, DateTimeOffset expiry) {
        using var context = new Ms2Context(test.Options);
        context.UgcMap.Add(new Maple2.Database.Model.UgcMap {
            OwnerId = owner, Name = "home", MapId = MapId, Indoor = false, Number = number, ExpiryTime = expiry,
        });
        context.SaveChanges();
    }

    [Test]
    public void ACheckWithAPlotToTakeBack_QueuesTheNextOne() {
        AddPlot(Owner, 1, DateTimeOffset.UtcNow.AddHours(-1));
        world.FieldPlotExpiryCheck();
        Assert.That(scheduler.Count, Is.EqualTo(1));
    }

    // The check fails as a whole (no database): the next one is still queued.
    [Test]
    public void ACheckThatFails_QueuesTheNextOne() {
        Set("gameStorage", null);
        Assert.DoesNotThrow(() => world.FieldPlotExpiryCheck());
        Assert.That(scheduler.Count, Is.EqualTo(1));
    }

    // A plot given up an hour ago opens in three days (the waiting time), another one runs out in an hour or in five
    // days: the first one due is the one the next check waits for.
    [TestCase(1, 1)]
    [TestCase(120, 71)]
    public void TheSoonestPlot_IsTheOneDueFirst(int ownedHours, int dueHours) {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AddPlot(0, 1, now.AddHours(-1));
        AddPlot(Owner, 2, now.AddHours(ownedHours));

        using GameStorage.Request db = test.Storage.Context();
        PlotInfo? plot = db.GetSoonestPlotFromExpire(TimeSpan.FromDays(3));
        Assert.That(plot?.ExpiryTime, Is.EqualTo(now.AddHours(dueHours).ToUnixTimeSeconds()).Within(5));
    }

    // The next check is at the first plot due, and a day away at most: a plot given up meanwhile has no check of its own.
    [TestCase(1, 1)]
    [TestCase(24 * 30, 24)]
    public void TheNextCheck_IsADayAwayAtMost(int ownedHours, int nextHours) {
        AddPlot(Owner, 1, DateTimeOffset.UtcNow.AddHours(ownedHours));
        long start = Environment.TickCount64;
        world.FieldPlotExpiryCheck();
        var timed = (System.Collections.IList) typeof(EventQueue).GetField("timedEvents", Any)!.GetValue(scheduler)!;
        Assert.That(timed, Has.Count.EqualTo(1));
        long due = (long) timed[0]!.GetType().GetProperty("ExecutionTime", Any)!.GetValue(timed[0])!;
        Assert.That(TimeSpan.FromMilliseconds(due - start), Is.EqualTo(TimeSpan.FromHours(nextHours)).Within(TimeSpan.FromMinutes(1)));
    }

    // A plot that is overdue and that no check takes (here a row of an owner id below zero; one whose write fails is the
    // same) stays the soonest one: the next check waits a minute, it does not run again at once without end.
    [Test]
    public void AnOverduePlotLeftAsItIs_DoesNotRunTheCheckAgainAtOnce() {
        AddPlot(-1, 1, DateTimeOffset.UtcNow.AddHours(-1));
        Assert.That(world.CheckPlots(), Is.EqualTo(TimeSpan.FromMinutes(1)));
    }

    // The debug command's check, asked for twice: the plot is taken back, and no second chain of checks starts.
    [Test]
    public void ACheckAskedFor_QueuesNone() {
        AddPlot(Owner, 1, DateTimeOffset.UtcNow.AddHours(-1));
        var service = (WorldService) RuntimeHelpers.GetUninitializedObject(typeof(WorldService));
        typeof(WorldService).GetField("worldServer", Any)!.SetValue(service, world);
        for (int i = 0; i < 2; i++) {
            service.UpdateFieldPlot(new FieldPlotRequest { MapId = -1 }, null!).GetAwaiter().GetResult();
        }
        Assert.That(scheduler.Count, Is.Zero);
        using var context = new Ms2Context(test.Options);
        Assert.That(context.UgcMap.Single(map => map.MapId == MapId).OwnerId, Is.Zero);
    }

    // A run of a scheduled event that fails does not end the event's schedule.
    [Test]
    public void AnEventRunThatFails_QueuesTheNextRun() {
        Set("globalPortalLookup", null);
        DateTime now = DateTime.Now;
        var portal = (GlobalPortalMetadata) RuntimeHelpers.GetUninitializedObject(typeof(GlobalPortalMetadata));
        void SetPortal(string name, object value) => typeof(GlobalPortalMetadata).GetProperty(name)!.SetValue(portal, value);
        SetPortal("Probability", 100);
        SetPortal("CycleTime", TimeSpan.FromHours(1));
        SetPortal("EndTime", now.AddDays(1));
        Assert.DoesNotThrow(() => typeof(WorldServer).GetMethod("GlobalPortal", Any)!.Invoke(world, [portal, now]));
        Assert.That(scheduler.Count, Is.EqualTo(1));
    }
}
