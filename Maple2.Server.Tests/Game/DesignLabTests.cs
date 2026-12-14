using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game.PacketHandlers;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// The design lab: one GameMaker room per character (/designlab), its owner's only, closed 5 minutes after the owner
// left; entered from the return field and left back to it; nothing in it rewards.
public class DesignLabTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Origin = 2000062;
    private const long Owner = 20000000001, OtherOwner = 20000000002;

    #region rules
    [TestCase(DesignLabAccess.Gm, true, 1, DesignLabRules.Refusal.None)]
    [TestCase(DesignLabAccess.Gm, false, 60, DesignLabRules.Refusal.NotGm)]
    [TestCase(DesignLabAccess.All, false, 10, DesignLabRules.Refusal.None)]
    [TestCase(DesignLabAccess.All, false, 9, DesignLabRules.Refusal.Level)]
    [TestCase(DesignLabAccess.All, true, 1, DesignLabRules.Refusal.None)]
    [TestCase(DesignLabAccess.Off, true, 60, DesignLabRules.Refusal.Off)]
    [TestCase(DesignLabAccess.Off, false, 60, DesignLabRules.Refusal.Off)]
    public void Access_GmAllOff(DesignLabAccess access, bool gm, short level, DesignLabRules.Refusal expected) {
        Assert.That(DesignLabRules.EntryRefusal(access, gm, level, dead: false, place: true), Is.EqualTo(expected));
    }

    [Test]
    public void Refuses_DeadOrFromAnotherPlace() {
        Assert.Multiple(() => {
            Assert.That(DesignLabRules.EntryRefusal(DesignLabAccess.Gm, true, 60, dead: true, place: true), Is.EqualTo(DesignLabRules.Refusal.Dead));
            Assert.That(DesignLabRules.EntryRefusal(DesignLabAccess.Gm, true, 60, dead: false, place: false), Is.EqualTo(DesignLabRules.Refusal.Place));
        });
    }

    [TestCase(null, DesignLabAccess.Gm)]
    [TestCase("", DesignLabAccess.Gm)]
    [TestCase("gm", DesignLabAccess.Gm)]
    [TestCase(" ALL ", DesignLabAccess.All)]
    [TestCase("off", DesignLabAccess.Off)]
    [TestCase("yes", DesignLabAccess.Gm)]
    public void Config_ParsesGmAllOff(string? value, DesignLabAccess expected) {
        Assert.That(Target.ParseDesignLab(value), Is.EqualTo(expected));
    }

    // Only the return field, a plain field of this channel, opens the lab: no dungeon, no instance (a home, a guild
    // house, a lab), no PvP match, no instanced-content server.
    [TestCase(false, InstanceType.none, false, false, Origin, true)]
    [TestCase(false, InstanceType.none, false, false, Origin + 1, false)]
    [TestCase(true, InstanceType.none, false, false, Origin, false)]
    [TestCase(false, InstanceType.ugcMap, false, false, Origin, false)]
    [TestCase(false, InstanceType.GameMaker, false, false, Origin, false)]
    [TestCase(false, InstanceType.none, true, false, Origin, false)]
    [TestCase(false, InstanceType.none, false, true, Origin, false)]
    public void Place_OnlyThePlainReturnField(bool dungeon, InstanceType instance, bool match, bool instancedServer, int fieldMap, bool expected) {
        Assert.That(DesignLabRules.Place(dungeon, instance, match, instancedServer, fieldMap, Origin), Is.EqualTo(expected));
    }

    // The close timer: an empty lab closes after 5 minutes, other fields after 10.
    [TestCase(true, 4, false)]
    [TestCase(true, 6, true)]
    [TestCase(false, 6, false)]
    [TestCase(false, 11, true)]
    public void EmptyLab_ClosesAfterFiveMinutes(bool lab, int minutes, bool over) {
        DateTime now = DateTime.UtcNow;
        Assert.Multiple(() => {
            Assert.That(DesignLabRules.EmptyTimeOver(now.AddMinutes(-minutes), now, lab), Is.EqualTo(over));
            Assert.That(DesignLabRules.EmptyTimeOver(null, now, lab), Is.False);
        });
    }

    [Test]
    public void OnlyTheOwnerEnters() {
        Assert.Multiple(() => {
            Assert.That(DesignLabRules.MayEnter(Owner, Owner), Is.True);
            Assert.That(DesignLabRules.MayEnter(Owner, OtherOwner), Is.False);
            Assert.That(DesignLabRules.MayEnter(0, OtherOwner), Is.True);
        });
    }

    // A login or a channel change on the lab's map goes to the return field: a lab room is entered by /designlab only.
    [TestCase(DesignLabRules.MapId, true)]
    [TestCase(Origin, false)]
    public void Login_OnTheLabMap_GoesToTheReturnField(int mapId, bool returns) {
        Assert.That(FieldEntryRules.DesignLabLogin(mapId), Is.EqualTo(returns));
    }
    #endregion

    #region factory
    private static FieldManager.Factory Factory() {
        var factory = (FieldManager.Factory) RuntimeHelpers.GetUninitializedObject(typeof(FieldManager.Factory));
        void Set(string name, object value) => typeof(FieldManager.Factory).GetField(name, Any)!.SetValue(factory, value);
        Set("logger", Serilog.Log.Logger);
        Set("mapLocks", new ConcurrentDictionary<int, SemaphoreSlim>());
        Set("fields", new ConcurrentDictionary<int, ConcurrentDictionary<int, FieldManager>>());
        Set("ownerRooms", new ConcurrentDictionary<(int MapId, long OwnerId), int>());
        return factory;
    }

    private static void SetRoom(FieldManager field, int roomId) =>
        typeof(FieldManager).GetField("<RoomId>k__BackingField", Any)!.SetValue(field, roomId);

    private static void SetGameMaker(FieldManager field) =>
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(field,
            new InstanceFieldMetadata(DesignLabRules.MapId, InstanceType.GameMaker, 0, false, 0, false, 0, 0, 0, 0));

    // A lab room as the factory makes it (the test map has no navmesh, so none is made).
    private static FieldManager Room(int roomId) {
        var field = (FieldManager) RuntimeHelpers.GetUninitializedObject(typeof(FieldManager));
        GC.SuppressFinalize(field);
        typeof(FieldManager).GetField("<MapId>k__BackingField", Any)!.SetValue(field, DesignLabRules.MapId);
        SetRoom(field, roomId);
        return field;
    }

    private static void Close(FieldManager field) =>
        typeof(FieldManager).GetField("<Disposed>k__BackingField", Any)!.SetValue(field, true);

    [Test]
    public void ReEntry_GetsTheSameRoom() {
        FieldManager.Factory factory = Factory();
        int made = 0;

        FieldManager? first = factory.GetDesignLab(Owner, 50, () => Room(++made), out bool fullFirst);
        FieldManager? again = factory.GetDesignLab(Owner, 50, () => Room(++made), out bool fullAgain);

        Assert.Multiple(() => {
            Assert.That(first, Is.Not.Null);
            Assert.That(again, Is.SameAs(first));
            Assert.That(made, Is.EqualTo(1));
            Assert.That(first!.DesignLabOwner, Is.EqualTo(Owner));
            Assert.That(factory.FindDesignLab(Owner), Is.SameAs(first));
            Assert.That(fullFirst || fullAgain, Is.False);
        });
    }

    [Test]
    public void TwoOwners_GetTwoRooms() {
        FieldManager.Factory factory = Factory();
        int made = 0;

        FieldManager? mine = factory.GetDesignLab(Owner, 50, () => Room(++made), out _);
        FieldManager? theirs = factory.GetDesignLab(OtherOwner, 50, () => Room(++made), out _);

        Assert.Multiple(() => {
            Assert.That(theirs, Is.Not.SameAs(mine));
            Assert.That(theirs!.RoomId, Is.Not.EqualTo(mine!.RoomId));
            Assert.That(theirs.DesignLabOwner, Is.EqualTo(OtherOwner));
            Assert.That(factory.FindDesignLab(OtherOwner), Is.SameAs(theirs));
        });
    }

    // Once the lab closed (its empty time over), the next entry opens a new room.
    [Test]
    public void ClosedLab_OpensANewRoom() {
        FieldManager.Factory factory = Factory();
        int made = 0;
        FieldManager first = factory.GetDesignLab(Owner, 50, () => Room(++made), out _)!;
        Close(first);

        FieldManager? next = factory.GetDesignLab(Owner, 50, () => Room(++made), out _);

        Assert.Multiple(() => {
            Assert.That(next, Is.Not.SameAs(first));
            Assert.That(made, Is.EqualTo(2));
            Assert.That(factory.FindDesignLab(Owner), Is.SameAs(next));
        });
    }

    // The channel's cap: no new lab past it; the owner of an open lab still goes back in; a closed lab frees a place.
    [Test]
    public void RoomCap_RefusesANewLab() {
        FieldManager.Factory factory = Factory();
        int made = 0;
        FieldManager mine = factory.GetDesignLab(Owner, 1, () => Room(++made), out _)!;

        FieldManager? refused = factory.GetDesignLab(OtherOwner, 1, () => Room(++made), out bool full);
        FieldManager? back = factory.GetDesignLab(Owner, 1, () => Room(++made), out bool fullBack);
        Close(mine);
        FieldManager? afterClose = factory.GetDesignLab(OtherOwner, 1, () => Room(++made), out bool fullAfter);

        Assert.Multiple(() => {
            Assert.That(refused, Is.Null);
            Assert.That(full, Is.True);
            Assert.That(back, Is.SameAs(mine));
            Assert.That(fullBack, Is.False);
            Assert.That(afterClose, Is.Not.Null);
            Assert.That(fullAfter, Is.False);
            Assert.That(made, Is.EqualTo(2));
        });
    }

    private static readonly FieldInfo EmptySince = typeof(FieldManager).GetField("fieldEmptySince", Any)!;

    // The owner comes back to a lab whose empty time runs: the time starts over, so the dispose loop does not close the
    // room the owner is entering.
    [Test]
    public void OwnersReturn_StartsTheEmptyTimeOver() {
        FieldManager.Factory factory = Factory();
        int made = 0;
        FieldManager first = factory.GetDesignLab(Owner, 50, () => Room(++made), out _)!;
        DateTime since = DateTime.UtcNow - TimeSpan.FromMinutes(4);
        EmptySince.SetValue(first, since);

        FieldManager? back = factory.GetDesignLab(Owner, 50, () => Room(++made), out _);

        Assert.Multiple(() => {
            Assert.That(back, Is.SameAs(first));
            Assert.That(EmptySince.GetValue(first), Is.Null);
            Assert.That(DesignLabRules.EmptyTimeOver((DateTime?) EmptySince.GetValue(first), since + TimeSpan.FromMinutes(6), true), Is.False);
        });
    }
    #endregion

    #region session
    private static MapMetadata Limited(MapMetadata map) =>
        map with { Limit = new MapMetadataLimit(0, 0, 0, 0, [], false, false, false, false, false, false, false) };

    // The character stands in its return field (Origin) at spot, with its open lab room 7 on the channel. gm: the
    // account is a GM's.
    private static (TestGameSession Test, FieldManager Origin, FieldManager Lab) InOrigin(bool gm, Vector3 spot, short level = 60) {
        var test = new TestGameSession();
        GameSession session = test.Start();
        test.AddMap(Limited(TestGameSession.Map(Origin)));
        test.AddMap(Limited(TestGameSession.Map(DesignLabRules.MapId, notInPlayedClient: true)));
        test.SetServerTable(new InstanceFieldTable(new Dictionary<int, InstanceFieldMetadata> {
            [DesignLabRules.MapId] = new(DesignLabRules.MapId, InstanceType.GameMaker, 0, false, 0, false, 0, 0, 0, 0),
        }));
        test.EnterMap(TestGameSession.Map(DesignLabRules.MapId, notInPlayedClient: true));
        FieldManager lab = session.Field!;
        test.EnterMap(TestGameSession.Map(Origin));
        FieldManager origin = session.Field!;
        QuestConditionWiringTests.SetSkills(test);
        QuestConditionWiringTests.ReadyFieldChange(test, lab);
        SetGameMaker(lab);
        SetRoom(lab, 7);
        lab.Players.Clear();
        // The way back reads the return field's entities as the way in read the lab's.
        typeof(FieldManager).GetField("<Entities>k__BackingField", Any)!.SetValue(origin, lab.Entities);

        FieldManager.Factory factory = session.FieldFactory;
        var fields = (ConcurrentDictionary<int, ConcurrentDictionary<int, FieldManager>>) typeof(FieldManager.Factory).GetField("fields", Any)!.GetValue(factory)!;
        fields.Clear();
        fields[Origin] = new ConcurrentDictionary<int, FieldManager> { [0] = origin };
        typeof(FieldManager.Factory).GetField("ownerRooms", Any)!.SetValue(factory, new ConcurrentDictionary<(int MapId, long OwnerId), int>());
        Assert.That(factory.GetDesignLab(session.CharacterId, 50, () => lab, out _), Is.SameAs(lab));

        Character character = session.Player.Value.Character;
        character.Level = level;
        character.ReturnMaps.Push(Origin);
        session.Player.Value.Account.AdminPermissions = gm ? AdminPermissions.GameMaster : AdminPermissions.None;
        session.Player.Position = spot;
        test.TakeSent();
        return (test, origin, lab);
    }

    // A GM opens the lab (its map is one the played client lacks: only the own room is let through) and leaves back to
    // the field and spot it came from.
    [Test]
    public void Gm_EntersTheLabAndLeavesBackToTheOrigin() {
        var spot = new Vector3(100, 200, 300);
        (TestGameSession test, FieldManager origin, FieldManager lab) = InOrigin(gm: true, spot);
        GameSession session = test.Session;
        Character character = session.Player.Value.Character;

        DesignLabRules.Refusal refusal = session.EnterDesignLab(DesignLabAccess.Gm, 50);
        FieldManager? inLab = session.Field;
        Vector3 returnSpot = character.ReturnPosition;
        int returnMap = character.ReturnMaps.Peek();

        bool left = session.LeaveDesignLab();

        Assert.Multiple(() => {
            Assert.That(refusal, Is.EqualTo(DesignLabRules.Refusal.None));
            Assert.That(inLab, Is.SameAs(lab));
            Assert.That(returnSpot, Is.EqualTo(spot));
            Assert.That(returnMap, Is.EqualTo(Origin));
            Assert.That(left, Is.True);
            Assert.That(session.Field, Is.SameAs(origin));
            Assert.That(session.Player.Position, Is.EqualTo(spot));
            Assert.That(test.World.Moves, Is.Empty);
        });
    }

    // The owner leaving its room is sent the construction event's removal, so its client's build mode ends with the
    // room; a player leaving a room it does not own is sent none.
    [TestCase(true)]
    [TestCase(false)]
    public void Leaving_TheLab_RemovesTheConstructionEvent(bool owner) {
        (TestGameSession test, FieldManager origin, FieldManager lab) = InOrigin(gm: true, new Vector3(1, 2, 3));
        GameSession session = test.Session;
        Assert.That(session.EnterDesignLab(DesignLabAccess.Gm, 50), Is.EqualTo(DesignLabRules.Refusal.None));
        if (!owner) {
            lab.SetDesignLabOwner(OtherOwner);
        }
        test.TakeSent();

        bool left = session.LeaveDesignLab();
        List<byte[]> events = test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.GameEvent).ToList();

        Assert.Multiple(() => {
            Assert.That(left, Is.True);
            Assert.That(session.Field, Is.SameAs(origin));
            if (owner) {
                Assert.That(events, Has.Count.EqualTo(1));
                Assert.That(Convert.ToHexString(events[0][2..]),
                    Is.EqualTo("02" + "01000000" + Convert.ToHexString(BitConverter.GetBytes(DesignLabRules.ConstructionEventId))), "a removal of the lab's event");
            } else {
                Assert.That(events, Is.Empty);
            }
        });
    }

    [Test]
    public void NonGm_IsRefusedUnderGm() {
        (TestGameSession test, FieldManager origin, FieldManager _) = InOrigin(gm: false, new Vector3(1, 2, 3));

        DesignLabRules.Refusal refusal = test.Session.EnterDesignLab(DesignLabAccess.Gm, 50);

        Assert.Multiple(() => {
            Assert.That(refusal, Is.EqualTo(DesignLabRules.Refusal.NotGm));
            Assert.That(test.Session.Field, Is.SameAs(origin));
            Assert.That(test.Session.Player.Value.Character.ReturnPosition, Is.EqualTo(Vector3.Zero));
        });
    }

    [Test]
    public void Refused_WhenDeadOrOff() {
        (TestGameSession test, FieldManager origin, FieldManager _) = InOrigin(gm: true, new Vector3(1, 2, 3));
        DesignLabRules.Refusal off = test.Session.EnterDesignLab(DesignLabAccess.Off, 50);
        typeof(FieldPlayer).GetProperty(nameof(FieldPlayer.IsDead), Any)!.SetValue(test.Session.Player, true);
        DesignLabRules.Refusal dead = test.Session.EnterDesignLab(DesignLabAccess.Gm, 50);

        Assert.Multiple(() => {
            Assert.That(off, Is.EqualTo(DesignLabRules.Refusal.Off));
            Assert.That(dead, Is.EqualTo(DesignLabRules.Refusal.Dead));
            Assert.That(test.Session.Field, Is.SameAs(origin));
        });
    }

    // From a field that is not the return field (a dungeon, an instance) the lab is not opened.
    [Test]
    public void Refused_FromADungeon() {
        var test = new TestGameSession();
        GameSession session = test.Start();
        test.EnterDungeon(TestGameSession.DungeonRoom(23000001, Origin));
        session.Player.Value.Character.ReturnMaps.Push(Origin);
        session.Player.Value.Account.AdminPermissions = AdminPermissions.GameMaster;

        Assert.That(session.EnterDesignLab(DesignLabAccess.Gm, 50), Is.EqualTo(DesignLabRules.Refusal.Place));
    }

    // Another character's way into the owner's room (its room id named) is refused with a chat line.
    [Test]
    public void SecondPlayer_CannotEnter() {
        (TestGameSession test, FieldManager origin, FieldManager lab) = InOrigin(gm: true, new Vector3(1, 2, 3));
        lab.SetDesignLabOwner(OtherOwner);
        test.AddMap(Limited(TestGameSession.Map(DesignLabRules.MapId)));

        bool prepared = test.Session.PrepareField(DesignLabRules.MapId, roomId: lab.RoomId);

        Assert.Multiple(() => {
            Assert.That(prepared, Is.False);
            Assert.That(test.Session.Field, Is.SameAs(origin));
            Assert.That(lab.Players, Is.Empty);
        });
    }

    // The lab's map as a played client has it (an ingest without a played client leaves it unmarked): a way in by the
    // map id alone (room 0, a login's or a channel change's) opens no room without an owner, for its owner neither.
    [TestCase(true)]
    [TestCase(false)]
    public void PlayedMap_RoomZero_IsRefused(bool owner) {
        (TestGameSession test, FieldManager origin, FieldManager lab) = InOrigin(gm: true, new Vector3(1, 2, 3));
        if (!owner) {
            lab.SetDesignLabOwner(OtherOwner);
        }
        test.AddMap(Limited(TestGameSession.Map(DesignLabRules.MapId)));
        var fields = (ConcurrentDictionary<int, ConcurrentDictionary<int, FieldManager>>) typeof(FieldManager.Factory).GetField("fields", Any)!
            .GetValue(test.Session.FieldFactory)!;

        bool prepared = test.Session.PrepareField(DesignLabRules.MapId, roomId: 0);

        Assert.Multiple(() => {
            Assert.That(prepared, Is.False);
            Assert.That(test.Session.Field, Is.SameAs(origin));
            Assert.That(fields.TryGetValue(DesignLabRules.MapId, out ConcurrentDictionary<int, FieldManager>? rooms) ? rooms.Values : [],
                Is.EquivalentTo(new[] { lab }));
            Assert.That(lab.Players, Is.Empty);
        });
    }

    // With the played client's map the owner's /designlab still enters the own room.
    [Test]
    public void PlayedMap_OwnerStillEnters() {
        (TestGameSession test, FieldManager _, FieldManager lab) = InOrigin(gm: true, new Vector3(1, 2, 3));
        test.AddMap(Limited(TestGameSession.Map(DesignLabRules.MapId)));

        DesignLabRules.Refusal refusal = test.Session.EnterDesignLab(DesignLabAccess.Gm, 50);

        Assert.Multiple(() => {
            Assert.That(refusal, Is.EqualTo(DesignLabRules.Refusal.None));
            Assert.That(test.Session.Field, Is.SameAs(lab));
        });
    }

    [Test]
    public void Leave_OutsideALab_DoesNothing() {
        (TestGameSession test, FieldManager origin, FieldManager _) = InOrigin(gm: true, new Vector3(1, 2, 3));

        Assert.That(test.Session.LeaveDesignLab(), Is.False);
        Assert.That(test.Session.Field, Is.SameAs(origin));
    }
    #endregion

    #region no rewards
    private const int Trophy = 90000001;

    // The character stands in a lab room (lab) or a plain field, with the exp tables a gain reads.
    private static TestGameSession InField(bool lab, Action<TestGameSession>? beforeStart = null) {
        var test = new TestGameSession();
        test.AddAchievement(TestGameSession.Trophy(Trophy, ConditionType.npc, [10]));
        test.SetTable(new CommonExpTable(new Dictionary<ExpType, CommonExpTable.Entry> {
            [ExpType.expDrop] = new(1, 0.4f),
            [ExpType.guildUserExp] = new(1, 0.4f),
        }));
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType>()));
        test.SetTable(new ChangeJobTable(new Dictionary<Job, ChangeJobMetadata>()));
        test.SetTable(new ChapterBookTable(new Dictionary<int, ChapterBookTable.Entry>()));
        test.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>> {
            [1] = Enumerable.Range(1, 99).ToDictionary(level => level, _ => 1000L),
        }, Enumerable.Range(1, 99).ToDictionary(level => level, _ => 50_000_000L)));
        test.SetTable(new PrestigeLevelRewardTable(new Dictionary<int, PrestigeLevelRewardMetadata>()));
        test.SetTable(new PrestigeLevelAbilityTable(new Dictionary<int, PrestigeLevelAbilityMetadata>()));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { characterMaxLevel = 99 });
        beforeStart?.Invoke(test);
        GameSession session = test.Start();
        ProgressionOrderTests.LoadConfig(test, session);
        test.EnterMap(TestGameSession.Map(lab ? DesignLabRules.MapId : Origin));
        if (lab) {
            SetGameMaker(session.Field!);
            session.Field!.SetDesignLabOwner(session.CharacterId);
        }
        session.Player.Value.Character.Level = 50;
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(session.Player, session.Field);
        test.TakeSent();
        return test;
    }

    private static int GroundItems(FieldManager field) =>
        ((System.Collections.ICollection) typeof(FieldManager).GetField("fieldItems", Any)!.GetValue(field)!).Count;

    // A kill's exp, its trophy/quest progress and its loot: none in a lab, all in a plain field.
    [TestCase(true)]
    [TestCase(false)]
    public void Kill_GrantsNothingInALab(bool lab) {
        TestGameSession test = InField(lab);
        GameSession session = test.Session;
        FieldManager field = session.Field!;

        long exp = session.Exp.AddExp(1000);
        session.ConditionUpdate(ConditionType.npc, targetLong: 21000001);
        field.DropItem(new Vector3(10, 20, 0), Vector3.Zero, new Item(TestGameSession.Metadata(20000001), 1, 1));

        Assert.Multiple(() => {
            Assert.That(exp, Is.EqualTo(lab ? 0 : 1000));
            Assert.That(session.Player.Value.Character.Exp, Is.EqualTo(lab ? 0 : 1000));
            Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(lab ? null : 1L));
            Assert.That(GroundItems(field), Is.EqualTo(lab ? 0 : 1));
            Assert.That(field.NoRewards, Is.EqualTo(lab));
        });
    }

    private const int KillNpc = 21000001;

    // A kill in the lab (a mob a script or an editor spawned) counts for no quest: a hunt condition stays at 0.
    [TestCase(true)]
    [TestCase(false)]
    public void Kill_CountsNoQuestInALab(bool lab) {
        TestGameSession test = InField(lab);
        QuestMetadata data = TestGameSession.QuestData(91000002);
        Quest quest = test.StartQuest(data with {
            Conditions = [new ConditionMetadata(ConditionType.npc, 5, new ConditionMetadata.Parameters(Integers: [KillNpc]), null)],
        });

        test.Session.ConditionUpdate(ConditionType.npc, codeLong: KillNpc, targetLong: test.Session.Field!.MapId);

        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(lab ? 0 : 1));
    }

    // A quest completed in the lab pays its exp as anywhere: it was done outside.
    [TestCase(true)]
    [TestCase(false)]
    public void QuestComplete_PaysItsExpInALab(bool lab) {
        TestGameSession test = InField(lab);
        QuestMetadata data = TestGameSession.QuestData(91000003);
        Quest quest = test.StartQuest(data with { CompleteReward = data.CompleteReward with { Exp = 500 } });

        bool completed = test.Session.Quest.Complete(quest);

        Assert.Multiple(() => {
            Assert.That(completed, Is.True);
            Assert.That(test.Session.Player.Value.Character.Exp, Is.EqualTo(500));
        });
    }

    // Exp earned outside the lab pays in it: an item's effect, an npc's trade (paysInLab), a guild check-in and an
    // experience orb from a box, mail or quest. The lab's own static exp and a common exp row of the room (expDrop) pay none.
    [TestCase(true)]
    [TestCase(false)]
    public void OutsideExp_PaysInALab_LabExpDoesNot(bool lab) {
        TestGameSession test = InField(lab);
        ExperienceManager exp = test.Session.Exp;
        Character character = test.Session.Player.Value.Character;

        exp.AddStaticExp(300, paysInLab: true);
        long itemEffect = character.Exp;
        exp.AddStaticExp(200);
        long labStatic = character.Exp - itemEffect;
        long guild = exp.AddExp(ExpType.guildUserExp);
        long drop = exp.AddExp(ExpType.expDrop);
        long beforeOrb = character.Exp;
        bool orbAdded = test.Session.Item.Inventory.Add(new Item(TestGameSession.Metadata(90000008), 1, 100));
        long orb = character.Exp - beforeOrb;

        Assert.Multiple(() => {
            Assert.That(orbAdded, Is.True);
            Assert.That(orb, Is.GreaterThan(0));
            Assert.That(itemEffect, Is.EqualTo(300));
            Assert.That(labStatic, Is.EqualTo(lab ? 0 : 200));
            Assert.That(guild, Is.GreaterThan(0));
            Assert.That(drop, lab ? Is.EqualTo(0) : Is.GreaterThan(0));
        });
    }

    // In a lab only what a player put down is picked up; an item the room spawned stays where it is.
    [TestCase(true)]
    [TestCase(false)]
    public void Pickup_OnlyPlayersItemsInALab(bool lab) {
        TestGameSession test = InField(lab);
        FieldManager field = test.Session.Field!;
        FieldItem spawned = field.SpawnItem(new Vector3(10, 20, 0), Vector3.Zero, new Item(TestGameSession.Metadata(20000001), 1, 1), null);
        FieldItem putDown = field.SpawnItem(new Vector3(10, 20, 0), Vector3.Zero, new Item(TestGameSession.Metadata(20000002), 1, 1), test.Session.Player);

        bool spawnedTaken = field.PickupItem(test.Session.Player, spawned.ObjectId, out _);
        bool putDownTaken = field.PickupItem(test.Session.Player, putDown.ObjectId, out _);

        Assert.Multiple(() => {
            Assert.That(spawnedTaken, Is.EqualTo(!lab));
            Assert.That(putDownTaken, Is.True);
        });
    }

    // Nothing leaves the room: not even what one player put down is picked up by another.
    [TestCase(true)]
    [TestCase(false)]
    public void Pickup_NotAnotherPlayersItemInALab(bool lab) {
        TestGameSession test = InField(lab);
        var other = new TestGameSession(test.Options);
        other.Start();
        FieldManager field = test.Session.Field!;
        FieldItem theirs = field.SpawnItem(new Vector3(10, 20, 0), Vector3.Zero, new Item(TestGameSession.Metadata(20000001), 1, 1), other.Session.Player);

        bool taken = field.PickupItem(test.Session.Player, theirs.ObjectId, out _);

        Assert.That(other.Session.CharacterId, Is.Not.EqualTo(test.Session.CharacterId));
        Assert.That(taken, Is.EqualTo(!lab));
    }

    // An item dropped from the bag in a lab stays in the bag, with the client's "cannot drop" box; in a plain field it
    // lands. One destroyed is gone in both.
    [TestCase(true)]
    [TestCase(false)]
    public void Drop_StaysInTheBagInALab(bool lab) {
        Item stack = null!;
        Item kept = null!;
        TestGameSession test = InField(lab, beforeStart: t => {
            stack = t.Store(TestGameSession.Metadata(20000001, type: 2), amount: 5);
            kept = t.Store(TestGameSession.Metadata(20000002, type: 2), amount: 1);
        });
        GameSession session = test.Session;
        session.Item.Inventory.Get(kept.Uid)!.Transfer = new ItemTransfer(TransferFlag.None);
        var handler = new ItemInventoryHandler();

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(4);
            writer.WriteLong(stack.Uid);
            writer.WriteInt(2);
        }));
        bool boxed = test.TakeSent().Any(packet => TestGameSession.Op(packet) == SendOp.Notice);
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(5);
            writer.WriteLong(kept.Uid);
        }));

        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Get(stack.Uid)!.Amount, Is.EqualTo(lab ? 5 : 3));
            Assert.That(GroundItems(session.Field!), Is.EqualTo(lab ? 0 : 1));
            Assert.That(boxed, Is.EqualTo(lab));
            Assert.That(session.Item.Inventory.Get(kept.Uid), Is.Null);
        });
    }

    // No trade, mail send or collect, or shop in a lab: each is refused before it is looked at (a trade with the map's
    // trade limit error, the rest with the "cannot use here" notice; a send also closes the mail window's wait).
    [TestCase("trade")]
    [TestCase("mail send")]
    [TestCase("mail collect")]
    [TestCase("mail bulk collect")]
    [TestCase("shop")]
    [TestCase("system shop")]
    public void Transfer_RefusedInALab(string request) {
        TestGameSession test = InField(lab: true);
        GameSession session = test.Session;
        string cannotUseHere = Hex(NoticePacket.Notice(NoticePacket.Flags.Alert | NoticePacket.Flags.Message, StringCode.s_err_cannot_use_here));
        var mail = new MailHandler { BanWordStorage = TestGameSession.BanWords() };
        PacketHandler<GameSession> handler = mail;
        Action<ByteWriter> write;
        string[] expected = [cannotUseHere];
        switch (request) {
            case "trade":
                handler = new TradeHandler();
                write = w => { w.WriteByte(0); w.WriteLong(12345); };
                expected = [Hex(TradePacket.Error(TradeError.s_trade_error_mapLimit))];
                break;
            case "mail send":
                write = w => { w.WriteByte(1); w.WriteUnicodeString("Someone"); };
                expected = [cannotUseHere, Hex(MailPacket.Error(MailError.s_mail_error_sendmail, 1))];
                break;
            case "mail collect":
                write = w => { w.WriteByte(11); w.WriteLong(1); };
                break;
            case "mail bulk collect":
                write = w => { w.WriteByte(19); w.WriteInt(1); w.WriteLong(1); };
                break;
            case "shop":
                handler = new ShopHandler { GameStorage = test.Storage };
                write = w => { w.WriteByte(4); w.WriteInt(1); w.WriteInt(1); w.WriteInt(1); };
                break;
            default:
                handler = new SystemShopHandler { ServerTableMetadata = test.ServerTableMetadata };
                write = w => { w.WriteByte(4); w.WriteByte(1); };
                break;
        }

        handler.Handle(session, TestGameSession.Packet(write));

        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(expected));
        Assert.That(session.Trade, Is.Null);
    }

    // No black market, meso market or meret market listing, purchase or collect, no account storage use and no box,
    // bank pass or red envelope used in a lab: each is refused, the item stays in the bag. A window that waits for its
    // answer gets its error answer: the black and meso markets their own "can't be used" error alone, the meret market
    // dialogs, the Lullu/limited box, the gacha and pet box and the treasure map the "cannot use here" notice and their
    // refusal answer (the gacha and pet box an empty result), the multi-open box dialog "Unable to open boxes". Browsing
    // the meret market goes on.
    [TestCase("black market add", 2)]
    [TestCase("black market remove", 3)]
    [TestCase("black market purchase", 5)]
    [TestCase("meso market create", 5)]
    [TestCase("meso market cancel", 6)]
    [TestCase("meso market purchase", 8)]
    [TestCase("meret market list", 13)]
    [TestCase("meret market relist", 18)]
    [TestCase("meret market free relist", 19)]
    [TestCase("meret market collect", 20)]
    [TestCase("meret market purchase", 30)]
    [TestCase("meret market ads", 103)]
    [TestCase("storage deposit", 0)]
    [TestCase("storage withdraw", 1)]
    [TestCase("storage mesos", 3)]
    [TestCase("home bank", 0)]
    [TestCase("box use", 0)]
    [TestCase("gacha use", 0)]
    [TestCase("pet box use", 0)]
    [TestCase("dungeon box use", 0)]
    [TestCase("lullu box use", 0)]
    [TestCase("treasure map use", 0)]
    [TestCase("bank pass use", 0)]
    [TestCase("red envelope use", 0)]
    [TestCase("box dialog", 0)]
    public void Transfer_MarketsAndBoxesRefusedInALab(string request, int command) {
        const int boxId = 20300001;
        Item box = null!;
        ItemFunction function = request switch {
            "gacha use" => ItemFunction.OpenGachaBox,
            "pet box use" => ItemFunction.OpenPetBox,
            "dungeon box use" => ItemFunction.OpenDungeonItemBox,
            "lullu box use" => ItemFunction.OpenItemBoxLullu,
            "treasure map use" => ItemFunction.TreasureMap,
            "bank pass use" => ItemFunction.OpenBank,
            "red envelope use" => ItemFunction.HongBao,
            _ => ItemFunction.OpenItemBox,
        };
        string parameters = function == ItemFunction.HongBao ? "itemId=20000001,totalCount=10,totalUser=2,durationSec=60" : "1,2,3";
        TestGameSession test = InField(lab: true, beforeStart: t =>
            box = t.Store(TestGameSession.Metadata(boxId, function: new ItemMetadataFunction(function, function.ToString(), parameters, false)), amount: 3));
        GameSession session = test.Session;
        long mesos = session.Currency.Meso;
        string cannotUseHere = Hex(NoticePacket.Notice(NoticePacket.Flags.Alert | NoticePacket.Flags.Message, StringCode.s_err_cannot_use_here));
        string[] expected = [cannotUseHere];
        PacketHandler<GameSession> handler;
        Action<ByteWriter> write = w => w.WriteByte((byte) command);
        if (request.StartsWith("black market")) {
            handler = new BlackMarketHandler { TableMetadata = test.TableMetadata, World = test.World };
            expected = [Hex(BlackMarketPacket.Error(BlackMarketError.s_blackmarket_error_not_useable, (byte) command))];
        } else if (request.StartsWith("meso market")) {
            handler = new MesoMarketHandler { ServerTableMetadata = test.ServerTableMetadata };
            expected = [Hex(MesoMarketPacket.Error(MesoMarketError.s_mesoMarket_error_shutDown))];
        } else if (request.StartsWith("meret market")) {
            handler = new MeretMarketHandler { TableMetadata = test.TableMetadata, ServerTableMetadata = test.ServerTableMetadata, BanWordStorage = TestGameSession.BanWords() };
            const long id = 77;
            switch (request) {
                case "meret market ads":
                    expected = [Hex(MeretMarketPacket.AdProducts())];
                    break;
                case "meret market list" or "meret market relist":
                    write = w => {
                        w.WriteByte((byte) command); w.WriteLong(id); w.WriteLong(1000); w.WriteBool(false);
                        w.WriteUnicodeString(""); w.WriteUnicodeString(""); w.WriteLong(0);
                    };
                    expected = [cannotUseHere, Hex(MeretMarketPacket.Error((byte) command, MeretMarketError.Common, ugcId: id))];
                    break;
                case "meret market collect":
                    expected = [cannotUseHere, Hex(MeretMarketPacket.Error(MeretMarketError.CollectKind, MeretMarketError.CollectFailed))];
                    break;
                case "meret market free relist":
                    write = w => { w.WriteByte((byte) command); w.WriteLong(id); };
                    expected = [cannotUseHere, Hex(MeretMarketPacket.Error((byte) command, MeretMarketError.Common, ugcId: id))];
                    break;
                case "meret market purchase":
                    write = w => {
                        w.WriteByte((byte) command); w.WriteByte(1); w.WriteInt(0); w.WriteLong(id); w.WriteInt(2); w.WriteInt(0);
                        w.WriteLong(0); w.WriteInt(0); w.WriteInt(1); w.WriteInt(0); w.WriteBool(false); w.WriteUnicodeString("");
                        w.WriteUnicodeString(""); w.WriteLong(500);
                    };
                    expected = [cannotUseHere, Hex(MeretMarketPacket.FailPurchase(1, 2, 0, 0, 1, 0, 0, 500, 0, id, 1))];
                    break;
            }
        } else if (request.StartsWith("storage")) {
            handler = new StorageInventoryHandler();
        } else if (request == "home bank") {
            handler = new HomeBankHandler { ServerTableMetadata = test.ServerTableMetadata };
            session.Player.Value.Account.PremiumTime = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds();
            write = w => w.WriteByte(HomeConvenienceRules.BankFromInventory);
        } else if (request == "box dialog") {
            handler = new ItemBoxHandler();
            write = w => { w.WriteInt(boxId); w.WriteShort((short) box.Rarity); w.WriteInt(1); w.WriteUnicodeString(""); };
            expected = [cannotUseHere, Hex(ItemBoxPacket.Open(boxId, 0, ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail))];
        } else {
            handler = new ItemUseHandler { GameStorage = test.Storage, TableMetadata = test.TableMetadata, BanWordStorage = null! };
            write = w => { w.WriteLong(box.Uid); w.WriteUnicodeString("single"); };
            if (request == "lullu box use") {
                expected = [cannotUseHere, Hex(ItemBoxPacket.Open(boxId, 0, ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail))];
            } else if (request == "gacha use") {
                expected = [cannotUseHere, Hex(ItemScriptPacket.Gacha(Array.Empty<Item>()))];
            } else if (request == "pet box use") {
                expected = [cannotUseHere, Hex(ItemScriptPacket.PetBox(Array.Empty<(Item Item, bool Special)>()))];
            } else if (request == "treasure map use") {
                expected = [cannotUseHere, Hex(ItemScriptPacket.TreasureMapFailed())];
            }
        }

        handler.Handle(session, TestGameSession.Packet(write));

        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(expected));
        Assert.That(session.Item.Inventory.Get(box.Uid)!.Amount, Is.EqualTo(3));
        Assert.That(session.Currency.Meso, Is.EqualTo(mesos));
        Assert.That(session.BankOpened, Is.False);
    }

    private static string Hex(ByteWriter packet) => Convert.ToHexString(packet.ToArray());

    [Test]
    public void Mastery_NotGainedInALab() {
        TestGameSession test = InField(lab: true);

        test.Session.Mastery[MasteryType.Fishing] = 100;

        Assert.That(test.Session.Mastery[MasteryType.Fishing], Is.EqualTo(0));
    }
    #endregion
}
