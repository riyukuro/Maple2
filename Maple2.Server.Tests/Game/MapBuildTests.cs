using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util.Sync;
using Maple2.Server.Tests.Database;

namespace Maple2.Server.Tests.Game;

// A move to a map that is not open yet: the map is made beside the thread of the field the player stands in, which goes
// on, and the move follows on that thread. The test's thread is the field's thread; a map is made when mayMake is set.
public class MapBuildTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Origin = 2000023;
    private const int Target = 2000062;
    private const int Other = 2000076;
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(8);
    // A wait that must not end.
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(200);

    private sealed class Recorder : FieldPacketHandler {
        public override RecvOp OpCode => RecvOp.RequestQuit;
        public int Handled;
        public override void Handle(GameSession session, IByteReader packet) => Handled++;
    }

    private TestGameSession test = null!;
    private GameSession session = null!;
    private FieldManager origin = null!;
    private FieldManager target = null!;
    private FieldManager.Factory factory = null!;
    private ManualResetEventSlim mayMake = null!;
    private readonly List<GameSession> others = [];
    private CancellationTokenSource cancel = null!;
    private int made;
    private bool fails;

    [SetUp]
    public void SetUp() {
        made = 0;
        fails = false;
        mayMake = new ManualResetEventSlim();
        test = new TestGameSession();
        session = BackgroundSaveTests.Playing(test);
        origin = session.Field!;
        Set(origin, "Metadata", Map(Origin));
        test.EnterMap(Map(Target));
        target = session.Field!;
        Set(target, "initialized", true);
        target.Players.Clear();
        session.Field = origin;
        Ready(test);
        factory = session.FieldFactory;
        SetFactory("logger", Serilog.Log.Logger);
        SetFactory("buildSlots", new SemaphoreSlim(4));
        SetFactory("dungeons", new ConcurrentDictionary<int, DungeonFieldManager>());
        SetFactory("subDungeonFields", new ConcurrentDictionary<int, DungeonFieldManager>());
        SetFactory("fields", new ConcurrentDictionary<int, ConcurrentDictionary<int, FieldManager>>());
        SetFactory("homes", new ConcurrentDictionary<long, HomeFieldManager>());
        SetFactory("ownerRooms", new ConcurrentDictionary<(int MapId, long OwnerId), int>());
        SetFactory("retired", new ConcurrentQueue<FieldManager>());
        FieldInfo ox = typeof(FieldManager.Factory).GetField("ugcOxEvents", Any)!;
        ox.SetValue(factory, Activator.CreateInstance(ox.FieldType));
        cancel = new CancellationTokenSource();
        SetFactory("cancel", cancel);
        SetFactory("<GameStorage>k__BackingField", test.Storage);
        SetFactory("<MapMetadata>k__BackingField", test.MapMetadata);
        factory.FieldMaker = (mapId, _, _) => Make(mapId);
        // The packet queue of a field: the test's field has no loop, and none of its own.
        FieldInfo queued = typeof(FieldManager).GetField("queuedPackets", Any)!;
        queued.SetValue(origin, Activator.CreateInstance(queued.FieldType));
        origin.Players[session.Player.ObjectId] = session.Player;
        test.TakeSentOps();
        WorldCallDeadline.FieldThread = true;
    }

    [TearDown]
    public void TearDown() {
        mayMake.Set();
        WorldCallDeadline.FieldThread = false;
        others.ForEach(other => other.Dispose());
        others.Clear();
        session.Dispose();
        mayMake.Dispose();
        cancel.Dispose();
    }

    // The air taxi asks for the navmesh file of the map; a name of its own per run, as other runs share the build output.
    private static readonly string XBlock = $"map_build_test_{Guid.NewGuid():N}";
    private static string MeshPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Navmeshes", $"{XBlock}.navmesh");

    [OneTimeSetUp]
    public void MakeMesh() {
        Directory.CreateDirectory(Path.GetDirectoryName(MeshPath)!);
        System.IO.File.WriteAllBytes(MeshPath, []);
    }

    [OneTimeTearDown]
    public void RemoveMesh() => System.IO.File.Delete(MeshPath);

    private static MapMetadata Map(int id) => TestGameSession.Map(id) with {
        XBlock = XBlock,
        CashCall = new MapMetadataCashCall(true, true, false, false, false),
        Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true),
    };

    private void SetFactory(string name, object value) => typeof(FieldManager.Factory).GetField(name, Any)!.SetValue(factory, value);
    private static void Set(FieldManager field, string name, object value) => typeof(FieldManager).GetField(name, Any)!.SetValue(field, value);
    private static int Reserved(FieldManager field) => (int) typeof(FieldManager).GetField("reservedEntries", Any)!.GetValue(field)!;

    // The session can move to the target map and makes maps beside its field's thread.
    private void Ready(TestGameSession player) {
        QuestConditionWiringTests.SetSkills(player);
        QuestConditionWiringTests.ReadyFieldChange(player, target);
        player.AddEnterableMap(Map(Other));
        player.Session.BuildsMapsBehind = true;
    }

    private FieldManager? Make(int mapId) {
        Interlocked.Increment(ref made);
        mayMake.Wait(Long);
        return fails || mapId != Target ? null : target;
    }

    // Going to a player in a home names the home's room: that home is entered, not a second one made of it. A planner is
    // asked for with -1 and is made.
    [Test]
    public void TheRoomOfAHome_IsTheHomeThatRuns_APlannerIsMade() {
        using var host = new TestGameSession().Start();
        test.EnterHome();
        var home = (HomeFieldManager) session.Field!;
        SetFactory("homes", new ConcurrentDictionary<long, HomeFieldManager> { [home.OwnerId] = home });
        test.SetServerTable(new InstanceFieldTable(new Dictionary<int, InstanceFieldMetadata> {
            [home.MapId] = new(home.MapId, InstanceType.ugcMap, 0, false, 0, false, 0, 0, 0, 0),
        }));
        SetFactory("<ServerTableMetadata>k__BackingField", session.ServerTableMetadata);
        SetFactory("<TableMetadata>k__BackingField", session.TableMetadata);
        var rooms = new List<int>();
        factory.FieldMaker = (_, _, roomId) => { rooms.Add(roomId); return null; };
        FieldManager? Get(long ownerId, int roomId) => (FieldManager?) typeof(FieldManager.Factory).GetMethod("GetInternal", Any)!
            .Invoke(factory, [home.MapId, ownerId, roomId]);

        Assert.Multiple(() => {
            Assert.That(Get(home.OwnerId, home.RoomId), Is.SameAs(home));
            Assert.That(Get(home.OwnerId, 0), Is.SameAs(home));
            Assert.That(rooms, Is.Empty);
        });
        Get(home.OwnerId, -1);
        Get(home.OwnerId + 1, home.RoomId + 1); // a home that does not run here any more is made as that home
        Assert.That(rooms, Is.EqualTo(new[] { -1, 0 }));
    }

    // Another player on the same channel, in a field of its own.
    private TestGameSession AnotherPlayer() {
        var second = new TestGameSession();
        Set(BackgroundSaveTests.Playing(second).Field!, "Metadata", Map(Origin));
        Ready(second);
        typeof(GameSession).GetField("<FieldFactory>k__BackingField", Any)!.SetValue(second.Session, factory);
        others.Add(second.Session);
        return second;
    }

    private void MakeBegins() => Assert.That(SpinWait.SpinUntil(() => Volatile.Read(ref made) > 0, Long), Is.True, "no map was asked for");

    private static bool Runs(FieldManager field, Func<bool> until, TimeSpan time) => SpinWait.SpinUntil(() => {
        field.RunFieldActions();
        field.Scheduler.InvokeAll();
        return until();
    }, time);

    private static void MoveEnds(FieldManager field, GameSession player) =>
        Assert.That(Runs(field, () => !player.WaitsForMap, Long), Is.True, "the wait for the map did not end");

    private void ProcessPackets() => typeof(FieldManager).GetMethod("ProcessPackets", Any)!.Invoke(origin, null);

    [Test]
    public void MoveToANewMap_TheFieldGoesOn_ThePlayerJoinsWhenItIsMade() {
        session.ChangeField(Target);
        MakeBegins();
        Assert.That(session.Field, Is.SameAs(origin));
        Assert.That(Runs(origin, () => !session.WaitsForMap, Short), Is.False);
        Assert.That(session.Field, Is.SameAs(origin));

        mayMake.Set();
        MoveEnds(origin, session);
        Assert.That(session.Field, Is.SameAs(target));
        Assert.That(made, Is.EqualTo(1));
        Assert.That(Reserved(target), Is.Zero, "the place held while the map was made stays taken");
    }

    // What the player sent after the request ran on the new map before (the move was over by then), never in between.
    [Test]
    public void PacketsSentMeanwhile_WaitForTheMove() {
        var handler = new Recorder();
        session.ChangeField(Target);
        origin.QueuePacket(handler, session, TestGameSession.Packet(_ => { }));
        ProcessPackets();
        Assert.That(handler.Handled, Is.Zero);

        fails = true;
        mayMake.Set();
        MoveEnds(origin, session);
        ProcessPackets();
        Assert.That(handler.Handled, Is.EqualTo(1));
    }

    [Test]
    public void TwoPlayersToOneNewMap_GetOneMap() {
        TestGameSession second = AnotherPlayer();
        FieldManager secondOrigin = second.Session.Field!;
        session.ChangeField(Target);
        second.Session.ChangeField(Target);
        MakeBegins();
        mayMake.Set();
        MoveEnds(origin, session);
        MoveEnds(secondOrigin, second.Session);

        Assert.That(session.Field, Is.SameAs(target));
        Assert.That(second.Session.Field, Is.SameAs(target));
        Assert.That(made, Is.EqualTo(1));
    }

    // A trigger asks for the move at every tick until the player is gone.
    [Test]
    public void TheSameMapAskedAgain_IsOneMove() {
        int moves = 0;
        for (int i = 0; i < 3; i++) {
            session.WhenMapReady(Target, 0, 0, () => moves++);
        }
        Assert.That(typeof(FieldManager.Factory).GetField("building", Any)!.GetValue(factory), Is.EqualTo(1), "a map is asked for at every tick");
        mayMake.Set();
        MoveEnds(origin, session);
        Assert.That(moves, Is.EqualTo(1));
        Assert.That(made, Is.EqualTo(1));
        Assert.That(Reserved(target), Is.Zero);
    }

    [Test]
    public void AnotherMapAskedMeanwhile_TakesThePlaceOfTheFirst() {
        bool first = false, second = false;
        session.WhenMapReady(Target, 0, 0, () => first = true);
        MakeBegins();
        session.WhenMapReady(Other, 0, 0, () => second = true);
        mayMake.Set();
        MoveEnds(origin, session);

        Assert.That(first, Is.False);
        Assert.That(second, Is.True);
        Assert.That(SpinWait.SpinUntil(() => Reserved(target) == 0 && factory.Running(Target, 0, 0) != null, Long), Is.True, "the first map keeps a place");
    }

    [Test]
    public void DisconnectWhileTheMapIsMade_LeavesNothingBehind() {
        bool moved = false;
        session.WhenMapReady(Target, 0, 0, () => moved = true);
        MakeBegins();
        session.Dispose();
        Assert.That(session.WaitsForMap, Is.False);
        mayMake.Set();

        // Once open, the map holds no place for the player: its empty time can close it.
        Assert.That(SpinWait.SpinUntil(() => factory.Running(Target, 0, 0) != null, Long), Is.True);
        Assert.That(Runs(origin, () => moved, Short), Is.False);
        Assert.That(Reserved(target), Is.Zero);
        Assert.That(target.Players, Is.Empty);
    }

    [Test]
    public void DisconnectWithTheMapMade_BeforeTheMove_LeavesNothingBehind() {
        bool moved = false;
        mayMake.Set();
        session.WhenMapReady(Target, 0, 0, () => moved = true);
        Assert.That(SpinWait.SpinUntil(() => Reserved(target) == 1, Long), Is.True);
        session.Dispose();
        Assert.That(Runs(origin, () => moved, Short), Is.False);
        Assert.That(Reserved(target), Is.Zero);
    }

    [Test]
    public void AMapThatCannotBeMade_RefusesTheMoveOnce_ThePlayerStays() {
        fails = true;
        mayMake.Set();
        session.ChangeField(Target);
        MoveEnds(origin, session);
        Assert.That(session.Field, Is.SameAs(origin));
        Assert.That(made, Is.EqualTo(1), "the move made the map again on the field's thread");
        // FieldEnter's error, once.
        Assert.That(test.TakeSentOps().Count(op => op == SendOp.RequestFieldEnter), Is.EqualTo(1));
        Assert.That(session.HoldsPackets(), Is.False);
    }

    [Test]
    public void ASaveBeingWritten_TheMoveWaitsBesideTheThread() {
        using var mayWrite = new ManualResetEventSlim();
        session.SavesBehind = true;
        session.BeforeWrite = () => mayWrite.Wait(Long);
        session.ChangeField(Target);
        MakeBegins();
        session.TimedSaveOnField(origin);
        mayMake.Set();
        Assert.That(Runs(origin, () => !session.WaitsForMap, Short), Is.False);
        Assert.That(session.Field, Is.SameAs(origin));

        mayWrite.Set();
        MoveEnds(origin, session);
        Assert.That(session.Field, Is.SameAs(target));
    }

    // A room whose time ran out closes only when the players it sends back are gone: their move runs on its thread.
    [Test]
    public void ARoomThatEnds_WaitsForTheMapItsPlayersGoTo() {
        Assert.That(origin.Players, Is.Not.Empty);
        // The test's field has no loop to end: its Dispose is taken as run.
        Set(origin, "disposing", 1);
        int sent = 0;
        void Back(FieldPlayer player) {
            sent++;
            player.Session.WhenMapReady(Target, 0, 0, () => origin.Players.Clear());
        }
        Assert.That(origin.CloseRoom(Back), Is.False);
        Assert.That(origin.CloseRoom(Back), Is.False);
        mayMake.Set();
        MoveEnds(origin, session);
        Assert.That(origin.CloseRoom(Back), Is.True);
        Assert.That(sent, Is.EqualTo(1));
    }

    [Test]
    public void AServerStop_WaitsForTheMapBeingMade_AndMakesNoOther() {
        session.WhenMapReady(Target, 0, 0, () => { });
        MakeBegins();
        Task stop = Task.Run(() => typeof(FieldManager.Factory).GetMethod("StopBuilding", Any)!.Invoke(factory, null));
        Assert.That(stop.Wait(Short), Is.False);
        mayMake.Set();
        Assert.That(stop.Wait(Long), Is.True);
        Assert.That(factory.Running(Target, 0, 0), Is.SameAs(target), "the stop does not see the map");
        Assert.That(factory.BuildAsync(Other, 0, 0).Result, Is.Null);
        Assert.That(made, Is.EqualTo(1));
    }

    // The ride an npc sells: the fare is taken with the move, not while the map is made.
    [TestCase(false)]
    [TestCase(true)]
    public void APaidRide_TakesNothingWhileTheMapIsMade(bool notMade) {
        fails = notMade;
        session.Currency.Meso = 1000;
        SellRide();
        MakeBegins();
        Assert.That(session.Currency.Meso, Is.EqualTo(1000));
        mayMake.Set();
        MoveEnds(origin, session);
        Assert.That(session.Field, Is.SameAs(notMade ? origin : target));
        Assert.That(session.Currency.Meso, Is.EqualTo(notMade ? 1000 : 900));
    }

    private void SellRide() {
        var state = new ScriptState(1, ScriptStateType.Job, false, null, [new CinematicContent("", NpcTalkButton.Close, 1, [], [])]);
        var script = new ScriptMetadata(11000016, ScriptType.Npc, new Dictionary<int, ScriptState> { [1] = state });
        session.NpcScript = new NpcScriptManager(session, null, script, state, NpcTalkType.Dialog) {
            JobCondition = new JobConditionMetadata(11000016, 0, 0, 0, JobCode.None, false, 0, 0, 0, 0, 100, 0, false, false, false, 0, false,
                JobCode.None, 0, Target, false, 50),
        };
        typeof(NpcScriptManager).GetMethod("PerformJobScript", Any)!.Invoke(session.NpcScript, null);
    }

    // A ride is refused to the dead: a player killed while its map is made stays and pays nothing (it would arrive healed).
    [TestCase("meso")]
    [TestCase("meret")]
    [TestCase("ticket")]
    [TestCase("npc")]
    public void KilledWhileTheMapIsMade_NoRide(string kind) {
        Item ticket = AskForRide(kind);
        MakeBegins();
        SetDead(true);
        mayMake.Set();
        MoveEnds(origin, session);
        Assert.Multiple(() => {
            Assert.That(session.Field, Is.SameAs(origin));
            Assert.That(session.Player.IsDead, Is.True);
            Assert.That((session.Currency.Meso, session.Currency.Meret, ticket.Amount), Is.EqualTo((Wallet, Wallet, 2)));
            Assert.That(Reserved(target), Is.Zero);
        });
    }

    // The same rides of a player who lives go and are paid.
    [TestCase("meso")]
    [TestCase("meret")]
    [TestCase("ticket")]
    [TestCase("npc")]
    public void AliveWhenTheMapIsMade_TheRideGoes(string kind) {
        Item ticket = AskForRide(kind);
        MakeBegins();
        mayMake.Set();
        MoveEnds(origin, session);
        Assert.That(session.Field, Is.SameAs(target));
        Assert.That((session.Currency.Meso < Wallet, session.Currency.Meret < Wallet, ticket.Amount),
            Is.EqualTo((kind is "meso" or "npc", kind == "meret", kind == "ticket" ? 1 : 2)));
    }

    // The client asks for no air taxi while its player is dead: no map is made for one.
    [TestCase("meso")]
    [TestCase("meret")]
    [TestCase("ticket")]
    public void AnAirTaxiOfTheDead_IsRefused(string kind) {
        SetDead(true);
        mayMake.Set();
        AskForRide(kind);
        Assert.That(session.WaitsForMap, Is.False);
        Assert.That(made, Is.Zero);
        Assert.That(session.Field, Is.SameAs(origin));
    }

    private const long Wallet = 1_000_000;

    private void SetDead(bool dead) => typeof(FieldPlayer).GetField("isDead", Any)!.SetValue(session.Player, dead);

    // Asks for a ride to the target map; returns the air taxi ticket the player has two of.
    private Item AskForRide(string kind) {
        session.Currency.Meso = Wallet;
        session.Currency.Meret = Wallet;
        session.Player.Value.Unlock.Maps.Add(Target);
        Set(origin, "<MapMetadata>k__BackingField", test.MapMetadata);
        ItemMetadata metadata = TestGameSession.Metadata(20300031);
        Item ticket = test.Store(metadata with { Property = metadata.Property with { Tag = ItemTag.air_taxi } }, 2);
        Assert.That(session.Item.Inventory.Add(ticket), Is.True);
        switch (kind) {
            case "npc":
                SellRide();
                break;
            case "ticket":
                object items = RuntimeHelpers.GetUninitializedObject(typeof(ItemUseHandler));
                typeof(ItemUseHandler).GetMethod("HandleCallAirTaxi", Any)!.Invoke(items,
                    [session, TestGameSession.Packet(writer => writer.WriteUnicodeString($"{Target}")), ticket]);
                break;
            default:
                new TaxiHandler {
                    MapMetadata = test.MapMetadata,
                    EntityMetadata = null!,
                    TaxiRoute = null!,
                    ServerTableMetadata = test.ServerTableMetadata,
                }.Handle(session, TestGameSession.Packet(writer => {
                    writer.WriteByte((byte) (kind == "meso" ? 3 : 4));
                    writer.WriteInt(Target);
                }));
                break;
        }
        return ticket;
    }

    // A random room portal's room is made the same way, once for everyone who asks meanwhile.
    [TestCase(false)]
    [TestCase(true)]
    public void ARoomPortal_ItsRoomIsMadeBesideTheField(bool notMade) {
        fails = notMade;
        origin.RoomFieldMaker = Make;
        FieldPortal portal = origin.SpawnPortal(new Portal(7, Target, -1, PortalType.Event, PortalActionType.Interact, Vector3.Zero, Vector3.Zero,
            new Vector3(200, 200, 250), 0, 0, true, false, true));
        portal.RandomRoom = new RandomRoomFieldMetadata(1, [Target], 0, "", 0, false);
        ((ConcurrentDictionary<int, ConcurrentDictionary<int, FieldManager>>) typeof(FieldManager.Factory).GetField("fields", Any)!.GetValue(factory)!)
            [Target] = new ConcurrentDictionary<int, FieldManager> { [target.RoomId] = target };

        Assert.That(origin.UsePortal(session, 7, ""), Is.True);
        MakeBegins();
        Assert.That(session.Field, Is.SameAs(origin));
        Assert.That(portal.RoomEntered, Is.Zero);
        mayMake.Set();
        MoveEnds(origin, session);
        Assert.That(session.Field, Is.SameAs(notMade ? origin : target));
        Assert.That(portal.RoomEntered, Is.EqualTo(notMade ? 0 : 1));
        Assert.That(made, Is.EqualTo(1));
    }
}
