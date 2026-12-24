using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Maple2.Model.Enum;
using Maple2.Model.Error;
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
        SetFactory("<GameStorage>k__BackingField", test.Storage);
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
        cancel.Dispose();
        cancel = new CancellationTokenSource();
        SetFactory("cancel", cancel);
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

    // The field boss of a run holds its empty field open until it is gone; the debug command's boss (run 0) does not, and
    // neither does a boss whose close is overdue (the World stopped during the run): it goes with the field, and the World
    // is told.
    [TestCase(5, 60_000, false)]
    [TestCase(0, 60_000, true)]
    [TestCase(5, -1, true)]
    public void AnEmptyFieldWithAFieldBoss_StaysWhileTheBossLives(int run, int holdMs, bool closes) {
        FieldManager field = Plain(90000400);
        var boss = (FieldNpc) RuntimeHelpers.GetUninitializedObject(typeof(FieldNpc));
        GC.SuppressFinalize(boss);
        var mobs = new ConcurrentDictionary<int, FieldNpc> { [9001] = boss };
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(field, mobs);
        typeof(FieldManager).GetField("worldBossObjectId", Any)!.SetValue(field, 9001);
        typeof(FieldManager).GetField("worldBossRun", Any)!.SetValue(field, (1000, run));
        typeof(FieldManager).GetField("worldBossHoldEnd", Any)!.SetValue(field, Environment.TickCount64 + holdMs);
        SetFactory("<World>k__BackingField", test.World);
        typeof(FieldManager).GetField("<FieldFactory>k__BackingField", Any)!.SetValue(field, factory);

        Assert.That(Pass(), Is.Null);
        Assert.That(field.Disposed, Is.EqualTo(closes));
        Assert.That(test.World.WorldBossesGone.Select(gone => (gone.MetadataId, gone.EventId)), Is.EqualTo(closes && run != 0 ? new[] { (1000, run) } : []));
        if (closes) {
            return;
        }

        mobs.Clear();
        Pass();
        Assert.That(field.Disposed, Is.False, "its empty time starts when the boss is gone");
        EmptyFor(field, 11);
        Pass();
        Assert.That(field.Disposed, Is.True);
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

    private static ConcurrentDictionary<int, byte> Arriving(FieldManager field) =>
        (ConcurrentDictionary<int, byte>) typeof(FieldManager).GetField("arriving", Any)!.GetValue(field)!;

    public enum Kind { Plain, Home, Lobby, Stage }

    // A running field of the factory that has been empty for longer than its time, and what holds its empty time (the
    // lobby for a dungeon's stage).
    private (FieldManager Field, FieldManager Clock) EmptyField(Kind kind) {
        switch (kind) {
            case Kind.Plain:
                FieldManager plain = Plain(90000400);
                return (plain, plain);
            case Kind.Home:
                HomeFieldManager home = OwnHome();
                return (home, home);
            default:
                (DungeonFieldManager lobby, DungeonFieldManager stage) = Dungeon(90000420);
                return (kind == Kind.Lobby ? lobby : stage, lobby);
        }
    }

    private int Listed => Fields.Values.Sum(rooms => rooms.Count) + Homes.Count + Dungeons.Count;

    // The field is empty for its time while a client still loads its map: it was closed under the player, who then
    // stood in a field whose thread had ended. It stays now, and closes once that player is gone again.
    [Test]
    public void AFieldAPlayerIsLoading_StaysOpen_AndClosesOnceThePlayerIsGone([Values] Kind kind) {
        (FieldManager field, FieldManager clock) = EmptyField(kind);
        Arriving(field)[1] = 0;

        Assert.That(Pass(), Is.Null);
        Assert.Multiple(() => {
            Assert.That((field.Disposed, clock.Disposed, field.Retired), Is.EqualTo((false, false, false)));
            Assert.That(Listed, Is.EqualTo(1));
        });

        // The player disconnects instead of entering.
        field.RemovePlayer(1, out _);
        EmptyFor(clock, 11);
        Assert.That(Pass(), Is.Null);
        Assert.Multiple(() => {
            Assert.That((field.Disposed, clock.Disposed), Is.EqualTo((true, true)));
            Assert.That(Listed, Is.Zero);
        });
    }

    // The same between the factory's answer and the spawn: the move has a place reserved.
    [Test]
    public void AReservedEntry_KeepsTheFieldOpen_UntilItIsReleased([Values] Kind kind) {
        (FieldManager field, FieldManager clock) = EmptyField(kind);
        Assert.That(field.TryReserveEntry(), Is.True);

        Assert.That(Pass(), Is.Null);
        Assert.That((field.Disposed, field.Retired, Listed), Is.EqualTo((false, false, 1)));

        field.ReleaseEntry();
        EmptyFor(clock, 11);
        Assert.That(Pass(), Is.Null);
        Assert.Multiple(() => {
            Assert.That((field.Disposed, Listed), Is.EqualTo((true, 0)));
            Assert.That(field.TryReserveEntry(), Is.False, "a closed field lets nobody in");
        });
    }

    // The leader's reset of the dungeon meets a member whose client still loads a stage.
    [Test]
    public void TheDungeonReset_IsRefusedWhileAMemberLoadsAStage() {
        (DungeonFieldManager lobby, DungeonFieldManager stage) = Dungeon(90000420);
        Arriving(stage)[1] = 0;
        MethodInfo dispose = typeof(FieldManager.Factory).GetMethod("DisposeDungeon", Any)!;

        Assert.That(dispose.Invoke(factory, [lobby]), Is.EqualTo(MigrationError.s_move_err_InsideDungeonUser));
        Assert.That((lobby.Retired, stage.Retired), Is.EqualTo((false, false)), "all of the room or none of it");

        Arriving(stage).Clear();
        Assert.That(dispose.Invoke(factory, [lobby]), Is.EqualTo(MigrationError.ok));
        Assert.That((lobby.Disposed, stage.Disposed), Is.EqualTo((true, true)));
    }

    // The maps here have no metadata, so a field the factory makes instead is null.
    [Test]
    public void TheFactory_DoesNotAnswerWithARetiredField([Values] Kind kind, [Values] bool byRoom) {
        (FieldManager field, _) = EmptyField(kind);
        if (kind == Kind.Home) {
            test.SetServerTable(new InstanceFieldTable(new Dictionary<int, InstanceFieldMetadata> {
                [field.MapId] = new(field.MapId, InstanceType.ugcMap, 0, false, 0, false, 0, 0, 0, 0),
            }));
        }
        bool dungeon = kind is Kind.Lobby or Kind.Stage;
        if (byRoom && !dungeon) {
            Fields[field.MapId] = new ConcurrentDictionary<int, FieldManager> { [77] = field };
        }
        FieldManager? Ask() => factory.Get(field.MapId, ownerId: kind == Kind.Home ? test.Session.AccountId : 0,
            roomId: dungeon ? field.RoomId : byRoom ? 77 : 0);
        Assert.That(Ask(), Is.SameAs(field));

        Assert.That(field.TryRetire(), Is.True);

        Assert.That(Ask(), Is.Null);
    }

    // A channel scale map and an open map: the closing room is passed over for one that runs.
    [Test]
    public void TheFactory_AnswersWithTheRunningRoomBesideARetiredOne([Values] bool channelScale) {
        FieldManager closing = Plain(90000400);
        FieldManager running = Plain(90000400);
        Fields[90000400] = new ConcurrentDictionary<int, FieldManager> { [0] = closing, [1] = running };
        if (channelScale) {
            test.SetServerTable(new InstanceFieldTable(new Dictionary<int, InstanceFieldMetadata> {
                [90000400] = new(90000400, InstanceType.channelScale, 0, false, 0, false, 0, 0, 0, 0),
            }));
        }
        closing.TryRetire();

        Assert.That(factory.Get(90000400), Is.SameAs(running));
    }

    // Several players at once come to fields that the dispose pass closes at the same time, each taking the factory's
    // answer, a reservation, the arrival and the entry as a move does. Nobody is ever in, or on the way into, a field
    // that was closed, no thread waits for another for ever, and every field that is left closes in the end.
    [Test]
    public void ManyArrivalsAgainstTheDisposePass_NobodyInAClosedField_AndAllCloseInTheEnd([Values] Kind kind) {
        const int rounds = 25;
        int entered = 0, refused = 0;
        var faults = new ConcurrentQueue<string>();
        FieldPlayer player = test.Session.Player;
        for (int round = 0; round < rounds; round++) {
            (FieldManager field, FieldManager clock) = EmptyField(kind);
            using var start = new Barrier(9);
            int late = round * 150;
            var threads = new List<Thread>();
            for (int i = 0; i < 8; i++) {
                int id = 100 + i;
                threads.Add(new Thread(() => {
                    start.SignalAndWait();
                    Thread.SpinWait(id * 37 % 400);
                    if (!field.TryReserveEntry()) {
                        Interlocked.Increment(ref refused);
                        return;
                    }
                    Arriving(field)[id] = 0;
                    field.ReleaseEntry();
                    Thread.SpinWait(200);
                    if (id % 4 != 0) { // the others disconnect while they load
                        field.Players[id] = player;
                    }
                    Arriving(field).TryRemove(id, out _);
                    if (id % 4 != 0) {
                        if (field.Retired || field.Disposed) {
                            faults.Enqueue($"{kind} {id} stands in a closed field");
                        }
                        Interlocked.Increment(ref entered);
                        field.Players.TryRemove(id, out _);
                    }
                }) { IsBackground = true });
            }
            MethodInfo close = kind switch {
                Kind.Lobby or Kind.Stage => typeof(FieldManager.Factory).GetMethod("DisposeDungeon", Any)!,
                _ => typeof(FieldManager.Factory).GetMethod("CloseField", Any)!,
            };
            object[] args = (kind is Kind.Lobby or Kind.Stage) ? [clock] : [field.MapId, 0, field];
            threads.Add(new Thread(() => {
                start.SignalAndWait();
                Thread.SpinWait(late); // each round closes a little later against the arrivals
                for (int i = 0; i < 3; i++) {
                    close.Invoke(factory, args);
                }
            }) { IsBackground = true });
            threads.ForEach(thread => thread.Start());
            Assert.That(threads.All(thread => thread.Join(5000)), Is.True, "no thread waits for ever");

            close.Invoke(factory, args);
            Assert.That((field.Disposed, clock.Disposed), Is.EqualTo((true, true)), "nobody is left: it closes");
            Homes.Clear();
        }
        TestContext.Out.WriteLine($"{kind}: {entered} entered, {refused} refused");
        Assert.That(faults, Is.Empty);
    }

    // A move goes into a running field, which then waits for the player; one into a closing field is refused with
    // the player still where it was.
    [Test]
    public void AMove_ReservesItsField_AndIsRefusedByAClosingOne() {
        test.EnterMap(TestGameSession.Map(90000400));
        FieldManager target = test.Session.Field!;
        test.EnterMap(TestGameSession.Map(90000401));
        FieldManager origin = test.Session.Field!;
        QuestConditionWiringTests.SetSkills(test);
        QuestConditionWiringTests.ReadyFieldChange(test, target);
        // The session's own maps know the target; this factory's do not, so it cannot make another field of it.
        SetFactory("<MapMetadata>k__BackingField", new TestGameSession().MapMetadata);
        typeof(Maple2.Server.Game.Session.GameSession).GetField("<FieldFactory>k__BackingField", Any)!.SetValue(test.Session, factory);
        Fields[target.MapId] = new ConcurrentDictionary<int, FieldManager> { [0] = target };
        target.Players.Clear();

        Assert.That(target.TryRetire(), Is.True);
        Assert.That(test.Session.PrepareField(target.MapId), Is.False);
        Assert.That(test.Session.Field, Is.SameAs(origin));

        typeof(FieldManager).GetField("retired", Any)!.SetValue(target, false);
        Assert.That(test.Session.PrepareField(target.MapId), Is.True);
        Assert.Multiple(() => {
            Assert.That(test.Session.Field, Is.SameAs(target));
            Assert.That(target.TryRetire(), Is.False, "the player is on the way in");
            target.RemovePlayer(test.Session.Player.ObjectId, out _);
            Assert.That(target.TryRetire(), Is.True, "the move gave its reservation back");
        });
    }

    // A room whose time runs out while a client still loads its map: nobody else gets in, the players inside go back
    // once each, and the room closes when the late one has entered and is sent back too.
    [Test]
    public void ARoomWhoseTimeRanOut_WaitsForThePlayerOnTheWayIn() {
        FieldPlayer player = test.Session.Player;
        FieldManager room = Plain(90000400);
        room.Players[player.ObjectId] = player;
        Arriving(room)[player.ObjectId + 1] = 0;
        int sent = 0;

        Assert.That(room.CloseRoom(_ => sent++), Is.False);
        Assert.That(room.CloseRoom(_ => sent++), Is.False);
        Assert.Multiple(() => {
            Assert.That(sent, Is.EqualTo(1), "sent back once");
            Assert.That(room.Disposed, Is.False);
            Assert.That(room.TryReserveEntry(), Is.False);
        });

        room.Players.Clear();
        room.RemovePlayer(player.ObjectId + 1, out _);
        Assert.That(room.CloseRoom(_ => sent++), Is.True);
        Assert.That((sent, room.Disposed), Is.EqualTo((1, true)));
    }

    // The room timer keeps closing at its later updates, also when the room's clock was started again meanwhile.
    [Test]
    public void ARoomTimer_ClosesTheRoomAfterTheLateArrival([Values] bool restarted) {
        DungeonRoomMetadata metadata = TestGameSession.DungeonRoom(90000420, 90000421) with {
            DurationTick = 900_000, FieldIds = [90000422], TimerType = DungeonTimerType.clock, IsExpireTimeOut = true,
        };
        test.EnterDungeon(metadata);
        ((DungeonFieldManager) test.Session.Field!).Players.Clear();
        DungeonFieldManager stage = test.AddRoomField(90000422);
        Run(stage);
        stage.StartRoomTimer();
        stage.RoomTimer!.Update(1_000);
        Arriving(stage)[1] = 0;

        stage.RoomTimer.Update(901_001);
        Assert.That((stage.Disposed, stage.Retired), Is.EqualTo((false, true)));

        if (restarted) {
            stage.RoomTimer.Clock.Restart(901_002, 900_000);
        }
        Arriving(stage).Clear();
        stage.RoomTimer.Update(901_051);
        Assert.That(stage.Disposed, Is.True);
    }
}
