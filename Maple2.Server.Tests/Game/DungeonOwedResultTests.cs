using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using Maple2.Tools;
using Maple2.Tools.Scheduler;

namespace Maple2.Server.Tests.Game;

// A dungeon room gets its result while one of its players is on the way from one field of the room to another: the
// player stands in no field then. It gets the result, with its reward, when it arrives, or before the save that ends
// its stay on the server; once in every case. Before, it got nothing. The room and map ids are made up.
public class DungeonOwedResultTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Room = 90000320;

    private TestGameSession test = null!;
    private DungeonFieldManager lobby = null!;
    private DungeonFieldManager stage = null!;
    private DungeonRoomRecord record = null!;
    private GameSession Session => test.Session;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, 90000321) with { GroupType = DungeonGroupType.normal };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>>()));
        test.SetServerTable(new GlobalDropItemBoxTable(new Dictionary<int, Dictionary<int, IList<GlobalDropItemBoxTable.Group>>>(),
            new Dictionary<int, IList<GlobalDropItemBoxTable.Item>>()));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType>()));
        test.SetTable(new InsigniaTable(new Dictionary<int, InsigniaTable.Entry>()));
        test.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>>(), new Dictionary<int, long>()));
        test.SetTable(new CommonExpTable(new Dictionary<ExpType, CommonExpTable.Entry>()));
        test.SetTable(new PrestigeLevelAbilityTable(new Dictionary<int, PrestigeLevelAbilityMetadata>()));
        test.SetTable(new CharacterAbilityTable(new Dictionary<int, CharacterAbilityTable.Entry>()));
        test.SetTable(new PaybackTable([]));
        test.SetTable(new GuildTable(
            new Dictionary<int, IReadOnlyDictionary<short, GuildTable.Buff>>(),
            new Dictionary<int, IReadOnlyDictionary<int, GuildTable.House>>(),
            new Dictionary<GuildNpcType, IReadOnlyDictionary<short, GuildTable.Npc>>(),
            new Dictionary<short, GuildTable.Property>()));
        test.Start();
        test.SavingConfig(Session);
        Session.Survival = new SurvivalManager(Session);
        Session.Ride = new RideManager(Session);
        typeof(GuildManager).GetField("session", Any)!.SetValue(Session.Guild, Session);
        typeof(GameSession).GetField(nameof(GameSession.Scheduler))!.SetValue(Session, new EventQueue(Serilog.Log.Logger));
        // What LeaveField clears and the test session is made without.
        foreach (string name in new[] { nameof(GameSession.InteractStarted), nameof(GameSession.CubeStarted) }) {
            typeof(GameSession).GetField(name)!.SetValue(Session, new HashSet<string>());
        }
        typeof(GameSession).GetField(nameof(GameSession.ItemLockStaging))!.SetValue(Session, new long[18]);
        typeof(GameSession).GetField(nameof(GameSession.DismantleStaging))!.SetValue(Session, new (long Uid, int Amount)[100]);

        // The test session is made as one whose move is stored already, after which nothing is given.
        typeof(GameSession).GetField("preMigrationSaved", Any)!.SetValue(Session, false);

        record = test.EnterDungeon(room);
        record.UserResults[test.CharacterId] = Session.Dungeon.UserRecord!;
        lobby = (DungeonFieldManager) Session.Field!;
        stage = test.AddRoomField(90000322);
        foreach (DungeonFieldManager field in new[] { lobby, stage }) {
            FieldEntryTests.Complete(field);
            typeof(DungeonFieldManager).GetField("resultLogger", Any)!.SetValue(field, Serilog.Log.Logger);
            typeof(FieldManager).GetField("<GameStorage>k__BackingField", Any)!.SetValue(field, test.Storage);
            typeof(FieldManager).GetField("<Rps>k__BackingField", Any)!.SetValue(field, new RpsMatchTable());
            typeof(FieldManager).GetField("<CoupleDance>k__BackingField", Any)!.SetValue(field, new CoupleDanceMatchTable());
        }
        record.Join(test.CharacterId, lobby);
        test.TakeSent();
    }

    // The first half of GameSession.MoveToField, up to the client's loading screen: out of the lobby, not in the stage.
    private void StartMove(DungeonFieldManager? to) {
        if (to != null) {
            record.Join(test.CharacterId, to);
        }
        typeof(GameSession).GetMethod("LeaveField", Any)!.Invoke(Session, null);
        if (to != null) {
            Session.Field = to;
            typeof(Actor<Maple2.Model.Game.Player>).GetField("<Field>k__BackingField", Any)!.SetValue(Session.Player, to);
        }
    }

    // With the one that waits for its closing photo.
    private int Results() {
        Session.Dungeon.SendHeldResult();
        return SentResults();
    }

    private int SentResults() => test.TakeSentOps().Count(op => op == SendOp.DungeonReward);

    // The player leaves the field, for another one of the room or out of it, or goes to another server, while its
    // photo shows: the result goes out before that, and never again.
    [TestCase("room")]
    [TestCase("out")]
    [TestCase("server")]
    [TestCase("closed")]
    public void AResultThatWaitsForItsPhotoGoesOutBeforeThePlayerLeaves(string way) {
        StartMove(stage);
        Assert.That(Session.EnterField(), Is.True);
        test.TakeSent();
        stage.ChangeState(DungeonState.Fail);
        Assert.That(SentResults(), Is.EqualTo(ClientVersion.IsGms2 ? 1 : 0));

        switch (way) {
            case "room":
                StartMove(lobby);
                break;
            case "out":
                StartMove(null);
                break;
            case "server":
                Session.MigrationSave();
                break;
            case "closed":
                typeof(GameSession).GetMethod("CloseLeaveField", Any)!.Invoke(Session, null);
                break;
        }

        Assert.That(SentResults(), Is.EqualTo(ClientVersion.IsGms2 ? 0 : 1));
        stage.SendDueResults(long.MaxValue);
        Assert.That(Results(), Is.Zero, "once");
    }

    // The player arrives after the room failed: its photo opens at the arrival, so its result waits from there.
    [Test]
    public void AnOwedResultWaitsFromItsOwnPhotoOn() {
        StartMove(stage);
        lobby.ChangeState(DungeonState.Fail);
        Assert.That(Session.EnterField(), Is.True);

        List<SendOp> sent = test.TakeSentOps();
        Assert.That(sent, Does.Contain(SendOp.RoomDungeon));
        Assert.That(sent.Count(op => op == SendOp.DungeonReward), Is.EqualTo(ClientVersion.IsGms2 ? 1 : 0));
        stage.SendDueResults(Environment.TickCount64 + 7000);
        Assert.That(SentResults(), Is.EqualTo(ClientVersion.IsGms2 ? 0 : 1));
    }

    [TestCase(DungeonState.Clear)]
    [TestCase(DungeonState.Fail)]
    public void AResultWhileThePlayerLoadsTheNextFieldComesAtItsArrival(DungeonState state) {
        StartMove(stage);

        lobby.ChangeState(state);
        Assert.That(Results(), Is.Zero, "nothing is sent into the loading screen");
        Assert.That(Session.EnterField(), Is.True);

        Assert.That(Results(), Is.EqualTo(1));
        Assert.That(Session.Dungeon.UserRecord!.IsDungeonSuccess, Is.EqualTo(state == DungeonState.Clear));
        stage.GiveOwedResult(Session.Player);
        Assert.That(Results(), Is.Zero, "once");
    }

    // The result was queued on the field the player stood in, and the player left that field before its next update.
    [Test]
    public void AResultQueuedOnTheFieldThePlayerJustLeftComesAtItsArrival() {
        StartMove(stage);
        Assert.That(Session.EnterField(), Is.True);
        test.TakeSent();
        lobby.ChangeState(DungeonState.Clear);

        StartMove(lobby);
        typeof(FieldManager).GetMethod("RunFieldActions", Any)!.Invoke(stage, null);
        Assert.That(Results(), Is.Zero);
        Assert.That(Session.EnterField(), Is.True);

        Assert.That(Results(), Is.EqualTo(1));
    }

    // The client is closed, or goes to another server, on the loading screen: the result is given before the save.
    [Test]
    public void AResultOwedToAPlayerWhoNeverArrivesIsGivenBeforeTheSaveOfItsMove() {
        StartMove(stage);
        lobby.ChangeState(DungeonState.Clear);

        Session.MigrationSave();

        Assert.That(Session.Dungeon.UserRecord!.IsDungeonSuccess, Is.True);
        Assert.That(record.TakeOwed(test.CharacterId), Is.Null);
    }

    [Test]
    public void AResultOwedToAPlayerWhoseConnectionEndsIsGivenBeforeItLeaves() {
        StartMove(stage);
        lobby.ChangeState(DungeonState.Clear);

        typeof(GameSession).GetMethod("CloseLeaveField", Any)!.Invoke(Session, null);

        Assert.That(Session.Dungeon.UserRecord!.IsDungeonSuccess, Is.True);
        Assert.That((record.TakeOwed(test.CharacterId), record.IsMember(test.CharacterId)), Is.EqualTo(((DungeonOwedResult?) null, false)));
    }

    // A player who left the room before its result still gets none.
    [Test]
    public void APlayerOutOfTheRoomIsOwedNothing() {
        StartMove(null);

        lobby.ChangeState(DungeonState.Clear);

        Assert.That(record.TakeOwed(test.CharacterId), Is.Null);
        Assert.That(Session.Dungeon.UserRecord!.IsDungeonSuccess, Is.False);
    }

    // GameSession.MoveToField tells the room of the new field before it leaves the old one.
    [Test]
    public void AMoveInsideTheRoomKeepsThePlayerAMember() {
        MoveToField(stage);

        Assert.That(record.IsMember(test.CharacterId), Is.True);
        Assert.That(lobby.Players.Count, Is.Zero);
    }

    // A move to the field the player stands in (a script's or a quest's move to its own map) loads like any other: the
    // leave of that field took the player out of the room, so a result during the loading was lost.
    [Test]
    public void AMoveToTheSameFieldKeepsThePlayerAMember() {
        MoveToField(lobby);

        Assert.That(record.IsMember(test.CharacterId), Is.True);
        Assert.That(lobby.Players.Count, Is.Zero);
        stage.ChangeState(DungeonState.Clear);
        Assert.That(record.TakeOwed(test.CharacterId), Is.Not.Null);
    }

    [Test]
    public void AfterAMoveToTheSameFieldTheNextLeaveEndsTheMembership() {
        StartMove(lobby);
        StartMove(null);

        Assert.That(record.IsMember(test.CharacterId), Is.False);
    }

    // The player arrives on its field's thread after the room looked where its players stand and before the result is
    // owed: the arrival finds nothing owed yet.
    [Test]
    public void AnArrivalWhileTheRoomTakesItsResultGetsIt() {
        AtTheMembersLookup lookup = HookMembersLookup();
        StartMove(stage);
        lookup.Action = () => Assert.That(Session.EnterField(), Is.True);

        lobby.ChangeState(DungeonState.Clear);
        Assert.That(lookup.Action, Is.Null, "the player arrived in between");
        Assert.That(Results(), Is.Zero, "its session is changed on its own field's thread only");
        typeof(FieldManager).GetMethod("RunFieldActions", Any)!.Invoke(stage, null);

        List<SendOp> sent = test.TakeSentOps().ToList();
        Assert.That(sent.Count(op => op == SendOp.DungeonReward), Is.EqualTo(1));
        Assert.That(sent, Does.Contain(SendOp.DungeonMission), "it was not told the stage end before");
        Assert.That(Session.Dungeon.UserRecord!.IsDungeonSuccess, Is.True);
    }

    // The same for a player who stood in one field of the room at the look and in another when the result is owed.
    [Test]
    public void AMoveWhileTheRoomTakesItsResultGetsIt() {
        AtTheMembersLookup lookup = HookMembersLookup();
        record.Join(test.CharacterId, lobby);
        // Another player's record: its player stands in no field, so the room looks whether it is on the way.
        record.UserResults[test.CharacterId + 1] = new DungeonUserRecord(Room, test.CharacterId + 1);
        lookup.Action = () => {
            StartMove(stage);
            Assert.That(Session.EnterField(), Is.True);
        };

        lobby.ChangeState(DungeonState.Clear);
        Assert.That(lookup.Action, Is.Null, "the player moved in between");
        typeof(FieldManager).GetMethod("RunFieldActions", Any)!.Invoke(stage, null);

        Assert.That(Results(), Is.EqualTo(1));
        Assert.That(Session.Dungeon.UserRecord!.IsDungeonSuccess, Is.True);
    }

    // A Colosseum room takes a result at every end of its run: two on one loading screen are both given, in their order.
    [Test]
    public void TwoResultsOwedAreBothGiven() {
        StartMove(stage);
        DungeonOwedResult Owed(DungeonState state) => new(state, 1, 5000, new Dictionary<long, bool>(), null);
        record.Owe(test.CharacterId, Owed(DungeonState.Clear));
        record.Owe(test.CharacterId, Owed(DungeonState.Fail));

        Assert.That(record.TakeOwed(test.CharacterId)?.State, Is.EqualTo(DungeonState.Clear));
        Assert.That(record.TakeOwed(test.CharacterId)?.State, Is.EqualTo(DungeonState.Fail));
        Assert.That(record.TakeOwed(test.CharacterId), Is.Null);

        record.Owe(test.CharacterId, Owed(DungeonState.Fail));
        record.Owe(test.CharacterId, Owed(DungeonState.Clear));
        Assert.That(Session.EnterField(), Is.True);

        Assert.That(record.TakeOwed(test.CharacterId), Is.Null);
        Assert.That(Session.Dungeon.UserRecord!.IsDungeonSuccess, Is.True);
        Assert.That(Session.Dungeon.UserRecord.TotalSeconds, Is.EqualTo((int) (5000 - record.StartTick) / 1000), "the result's own end");
    }

    private void MoveToField(DungeonFieldManager to) {
        var stopped = Assert.Throws<TargetInvocationException>(() => typeof(GameSession).GetMethod("MoveToField", Any)!.Invoke(Session,
            [to, -1, default(System.Numerics.Vector3), default(System.Numerics.Vector3)]));
        // The test player cannot be disposed and spawned again; all of the move before that has run.
        Assert.That(stopped!.InnerException!.StackTrace, Does.Not.Contain("LeaveField").And.Contain("MoveToField"));
        Assert.That(Session.Field, Is.SameAs(to));
    }

    // Runs an action once when the room looks up one of its members, which it does between its look at the fields and
    // the owing of the result.
    private sealed class AtTheMembersLookup : IEqualityComparer<long> {
        public System.Action? Action;

        public bool Equals(long x, long y) => x == y;

        public int GetHashCode(long value) {
            System.Action? action = Action;
            Action = null;
            action?.Invoke();
            return value.GetHashCode();
        }
    }

    private AtTheMembersLookup HookMembersLookup() {
        var lookup = new AtTheMembersLookup();
        FieldInfo members = typeof(DungeonRoomRecord).GetField("members", Any)!;
        members.SetValue(record, System.Activator.CreateInstance(members.FieldType, lookup));
        return lookup;
    }
}
