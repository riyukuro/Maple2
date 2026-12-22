using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.DebugGraphics;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Serilog;

namespace Maple2.Server.Tests.Game;

// The factory's dispose loop against the fields a player is in, on the way into, or just named by the factory.
public class FieldRetireTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private TestGameSession test = null!;
    private FieldManager.Factory factory = null!;
    private CancellationTokenSource cancel = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
        factory = (FieldManager.Factory) RuntimeHelpers.GetUninitializedObject(typeof(FieldManager.Factory));
        GC.SuppressFinalize(factory);
        cancel = new CancellationTokenSource();
        SetFactory("logger", Log.Logger);
        SetFactory("mapLocks", new ConcurrentDictionary<int, SemaphoreSlim>());
        SetFactory("fields", new ConcurrentDictionary<int, ConcurrentDictionary<int, FieldManager>>());
        SetFactory("homes", new ConcurrentDictionary<long, HomeFieldManager>());
        SetFactory("ownerRooms", new ConcurrentDictionary<(int MapId, long OwnerId), int>());
        SetFactory("retired", new ConcurrentQueue<FieldManager>());
        SetFactory("dungeons", new ConcurrentDictionary<int, DungeonFieldManager>());
        SetFactory("subDungeonFields", new ConcurrentDictionary<int, DungeonFieldManager>());
        FieldInfo ox = typeof(FieldManager.Factory).GetField("ugcOxEvents", Any)!;
        ox.SetValue(factory, Activator.CreateInstance(ox.FieldType));
        SetFactory("cancel", cancel);
        SetFactory("<ServerTableMetadata>k__BackingField", test.ServerTableMetadata);
        // The maps made here have no metadata: a field the factory would make is null, never the old one.
        SetFactory("<MapMetadata>k__BackingField", test.MapMetadata);
        test.SetServerTable(new InstanceFieldTable(new Dictionary<int, InstanceFieldMetadata>()));
    }

    [TearDown]
    public void TearDown() => cancel.Dispose();

    private void SetFactory(string name, object value) => typeof(FieldManager.Factory).GetField(name, Any)!.SetValue(factory, value);
    private T Get<T>(string name) => (T) typeof(FieldManager.Factory).GetField(name, Any)!.GetValue(factory)!;
    private ConcurrentDictionary<int, ConcurrentDictionary<int, FieldManager>> Fields => Get<ConcurrentDictionary<int, ConcurrentDictionary<int, FieldManager>>>("fields");
    private ConcurrentDictionary<long, HomeFieldManager> Homes => Get<ConcurrentDictionary<long, HomeFieldManager>>("homes");
    private ConcurrentDictionary<int, DungeonFieldManager> Dungeons => Get<ConcurrentDictionary<int, DungeonFieldManager>>("dungeons");
    private ConcurrentDictionary<int, DungeonFieldManager> Stages => Get<ConcurrentDictionary<int, DungeonFieldManager>>("subDungeonFields");

    // What Dispose needs of a running field: its thread, its token, its navigation (one whose dispose does nothing;
    // none makes the dispose throw).
    private static void Run(FieldManager field, bool disposeThrows = false) {
        var stop = new CancellationTokenSource();
        var thread = new Thread(() => stop.Token.WaitHandle.WaitOne()) { IsBackground = true };
        typeof(FieldManager).GetField("thread", Any)!.SetValue(field, thread);
        typeof(FieldManager).GetField("cancel", Any)!.SetValue(field, stop);
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(field,
            disposeThrows ? null : RuntimeHelpers.GetUninitializedObject(typeof(Navigation)));
        typeof(FieldManager).GetField("<DebugGraphicsContext>k__BackingField", Any)!.SetValue(field, new HeadlessGraphicsContext());
        thread.Start();
    }

    private static void EmptyFor(FieldManager field, double minutes) =>
        typeof(FieldManager).GetField("fieldEmptySince", Any)!.SetValue(field, DateTime.UtcNow - TimeSpan.FromMinutes(minutes));

    // A plain field of the factory, empty for longer than its time.
    private FieldManager Plain(int mapId, bool disposeThrows = false) {
        test.EnterMap(TestGameSession.Map(mapId));
        FieldManager field = test.Session.Field!;
        field.Players.Clear();
        Run(field, disposeThrows);
        Fields[mapId] = new ConcurrentDictionary<int, FieldManager> { [0] = field };
        EmptyFor(field, 11);
        return field;
    }

    private HomeFieldManager OwnHome(bool disposeThrows = false) {
        test.EnterHome();
        var home = (HomeFieldManager) test.Session.Field!;
        home.Players.Clear();
        Run(home, disposeThrows);
        Homes[test.Session.AccountId] = home;
        EmptyFor(home, 11);
        return home;
    }

    // A dungeon room with a lobby and one stage, empty for longer than its grace time.
    private (DungeonFieldManager Lobby, DungeonFieldManager Stage) Dungeon(int id, bool disposeThrows = false) {
        test.EnterDungeon(TestGameSession.DungeonRoom(id, id + 1));
        var lobby = (DungeonFieldManager) test.Session.Field!;
        DungeonFieldManager stage = test.AddRoomField(id + 2);
        lobby.Players.Clear();
        typeof(FieldManager).GetField("<RoomId>k__BackingField", Any)!.SetValue(lobby, id);
        typeof(FieldManager).GetField("<RoomId>k__BackingField", Any)!.SetValue(stage, id + 5);
        Run(lobby, disposeThrows);
        Run(stage);
        Dungeons[id] = lobby;
        Stages[id + 5] = stage;
        EmptyFor(lobby, 6);
        return (lobby, stage);
    }

    // One pass of the dispose loop (the next one comes a minute later); the exception that ended it, if any.
    private Exception? Pass(int runMs = 500) {
        Exception? error = null;
        var loop = new Thread(() => {
            try {
                typeof(FieldManager.Factory).GetMethod("DisposeLoop", Any)!.Invoke(factory, null);
            } catch (TargetInvocationException ex) {
                error = ex.InnerException;
            }
        }) { IsBackground = true };
        loop.Start();
        Thread.Sleep(runMs);
        cancel.Cancel();
        Assert.That(loop.Join(5000), Is.True, "the dispose loop ended");
        return error;
    }

    [Test]
    public void ADungeonWhoseDisposeThrows_DoesNotEndTheLoop() {
        (DungeonFieldManager lobby, DungeonFieldManager stage) = Dungeon(90000420, disposeThrows: true);

        Exception? error = Pass();

        Assert.Multiple(() => {
            Assert.That(error, Is.Null);
            Assert.That(lobby.Disposed, Is.False, "its dispose threw");
            Assert.That(stage.Disposed, Is.True, "the room's other field is closed");
            Assert.That((Dungeons.Count, Stages.Count), Is.EqualTo((0, 0)));
        });
    }

    [Test]
    public void AHomeWhoseDisposeThrows_DoesNotEndTheLoop() {
        OwnHome(disposeThrows: true);

        Exception? error = Pass();

        Assert.Multiple(() => {
            Assert.That(error, Is.Null);
            Assert.That(Homes, Is.Empty, "a field that failed to close is not entered again");
        });
    }

    [Test]
    public void APlainFieldWhoseDisposeThrows_LeavesTheList() {
        Plain(90000400, disposeThrows: true);

        Assert.That(Pass(), Is.Null);
        Assert.That(Fields[90000400], Is.Empty, "a field that failed to close is not entered again");
    }

    // The server's stop closes the fields after the one that failed too.
    [Test]
    public void AtTheStop_AFieldWhoseDisposeThrows_DoesNotKeepTheOthersOpen() {
        Plain(90000400, disposeThrows: true);
        FieldManager other = Plain(90000401);
        (DungeonFieldManager lobby, DungeonFieldManager stage) = Dungeon(90000420);
        var loop = new Thread(() => { });
        SetFactory("thread", loop);
        loop.Start();

        Assert.That(factory.Dispose, Throws.Nothing);
        Assert.That((other.Disposed, lobby.Disposed, stage.Disposed), Is.EqualTo((true, true, true)));
    }
}
