using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.DebugGraphics;
using Maple2.Server.Game.Manager.Field;
using Maple2.Model.Game;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// The rooms of the random room portals (room_random.xml: the hat realms of groups 1, 2 and 4, the shadow gates of
// group 3). Every hat realm map names itself as its enterReturnId (80000010 returns to 80000010), and its leave
// portals are type 1 (DungeonReturnToLobby) with no target map. Entering the realm saved the realm as the return
// field, so the pause menu's leave and the expired clock loaded the realm again, and the leave portal was refused
// as a dungeon lobby portal outside a dungeon: the realm could not be left (GitHub issue #154).
public class PortalRoomReturnTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Origin = 2000014;
    private static readonly Vector3 Spot = new(1234, -567, 1800);

    // Every room map of room_random.xml with its enterReturnId (0 = none).
    private static readonly (int MapId, int EnterReturnId)[] RoomMaps = [
        (80000001, 80000001), (80000004, 80000004), (80000006, 80000006), (80000007, 80000007), (80000008, 80000008),
        (80000009, 80000009), (80000010, 80000010), (80000012, 80000012), (80000013, 80000013),
        (80000017, 80000017), (80000018, 80000018), (80000019, 80000019), (80000020, 80000020),
        (3000002, 0), (3000013, 0), (3000015, 0), (3000017, 0), (3000021, 0), (3000036, 0), (3000038, 0), (3000039, 0),
        (3000045, 0), (3000046, 0), (3000054, 0), (3000056, 0), (3000058, 0), (3000062, 0), (3000076, 0), (3000083, 0),
        (3000084, 0), (3000085, 0), (3000086, 0), (3000087, 0), (3000088, 0), (3000091, 0), (3000104, 0), (3000110, 0),
        (3000111, 0), (3000114, 0), (3000137, 0), (3000147, 0), (3000203, 0),
    ];

    private static IEnumerable<TestCaseData> AllRoomMaps() =>
        RoomMaps.Select(room => new TestCaseData(room.MapId, room.EnterReturnId).SetArgDisplayNames(room.MapId.ToString()));

    private static MapMetadata Map(int id, int enterReturnId) {
        MapMetadata map = TestGameSession.Map(id);
        return map with {
            Property = map.Property with { EnterReturnId = enterReturnId },
            Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true),
        };
    }

    // The room saves no return field: the field the portal stood in stays the way out.
    [TestCaseSource(nameof(AllRoomMaps))]
    public void EnteringTheRoom_SavesNoReturnField(int mapId, int enterReturnId) {
        Assert.That(FieldEntryRules.SavesReturnMap(InstanceType.none, false, false, enterReturnId, portalRoom: true), Is.False);
    }

    // The same map entered otherwise (a GM warp) is an open field and saves its enterReturnId as before.
    [Test]
    public void TheRealmMapOutsideARoom_StillSavesItself() {
        Assert.That(FieldEntryRules.SavesReturnMap(InstanceType.none, false, false, 80000010, portalRoom: false), Is.True);
    }

    // The player came in by the portal at Spot in the origin field; the room's leave portal (type 1, no target map)
    // leads back there.
    [TestCaseSource(nameof(AllRoomMaps))]
    public void TheLeavePortal_LeadsBackToThePortalSpot(int mapId, int enterReturnId) {
        var test = new TestGameSession();
        GameSession session = test.Start();
        MapMetadata roomMap = Map(mapId, enterReturnId);
        test.AddMap(roomMap, Map(Origin, Origin));
        test.EnterMap(Map(Origin, Origin));
        FieldManager origin = session.Field!;
        test.EnterMap(roomMap);
        FieldManager room = session.Field!;
        room.PortalRoom = true;
        QuestConditionWiringTests.SetSkills(test);
        QuestConditionWiringTests.ReadyFieldChange(test, origin);
        Character character = session.Player.Value.Character;
        character.ReturnMaps.Push(Origin);
        character.ReturnPosition = Spot;
        FieldInfo portals = typeof(FieldManager).GetField("fieldPortals", BindingFlags.Instance | BindingFlags.NonPublic)!;
        portals.SetValue(room, System.Activator.CreateInstance(portals.FieldType));
        room.SpawnPortal(new Portal(2, 0, 0, PortalType.DungeonReturnToLobby, PortalActionType.Interact, Vector3.Zero, Vector3.Zero,
            new Vector3(150, 150, 150), 0, 0, true, true, true));
        session.Player.Position = Vector3.Zero;

        Assert.That(room.UsePortal(session, 2, ""), Is.True);

        Assert.Multiple(() => {
            Assert.That(session.Field, Is.SameAs(origin));
            Assert.That(session.Player.Position, Is.EqualTo(Spot));
        });
    }

    // The origin field with a random room portal at Spot whose room is the given map (room_random.xml's room: its
    // clock is durationTick, no user limit). The player stands at the portal, with the origin as its return field.
    // The room the portal opens is a test field, made ready for the entry (FieldFactory.Create holds it by its id).
    private static (FieldManager Origin, FieldManager Room, FieldPortal Portal) RealmPortal(TestGameSession test, MapMetadata roomMap,
                                                                                           int durationTick = 0) {
        GameSession session = test.Session;
        test.AddMap(roomMap, Map(Origin, Origin));
        test.EnterMap(roomMap);
        FieldManager room = session.Field!;
        typeof(FieldManager).GetField("initialized", Any)!.SetValue(room, true);
        test.EnterMap(Map(Origin, Origin));
        FieldManager origin = session.Field!;
        QuestConditionWiringTests.SetSkills(test);
        QuestConditionWiringTests.ReadyFieldChange(test, room);
        var fields = (ConcurrentDictionary<int, ConcurrentDictionary<int, FieldManager>>) typeof(FieldManager.Factory)
            .GetField("fields", Any)!.GetValue(session.FieldFactory)!;
        fields[room.MapId][room.RoomId] = room;
        origin.RoomFieldMaker = _ => room;
        session.Player.Value.Character.ReturnMaps.Push(Origin);
        session.Player.Position = Spot;
        FieldPortal portal = origin.SpawnPortal(new Portal(7, roomMap.Id, -1, PortalType.Event, PortalActionType.Interact, Spot, Vector3.Zero,
            new Vector3(200, 200, 250), 0, 0, true, false, true));
        portal.RandomRoom = new RandomRoomFieldMetadata(1, [roomMap.Id], durationTick, "", 0, false);
        return (origin, room, portal);
    }

    // The room's leave portal (type 1, no target map) at the player.
    private static void LeavePortal(FieldManager room, GameSession session) {
        room.SpawnPortal(new Portal(2, 0, 0, PortalType.DungeonReturnToLobby, PortalActionType.Interact, Vector3.Zero, Vector3.Zero,
            new Vector3(150, 150, 150), 0, 0, true, true, true));
        session.Player.Position = Vector3.Zero;
    }

    // The realm portal opens a Random field (FieldType 1, sent in FieldEnter): the client keeps the channel change and
    // the OpenMassive portal shut in it, and the server refuses both (ChannelHandler, ItemUseHandler). Before, the room
    // was a Default field, so a channel change from inside the realm went to a plain field of the realm's map. The
    // entry keeps the origin as the return field and the portal's spot, and the leave portal goes back there.
    [Test]
    public void TheRealmPortal_OpensARandomRoomThatLeadsBackToTheSpot() {
        var test = new TestGameSession();
        GameSession session = test.Start();
        (FieldManager origin, FieldManager room, FieldPortal portal) = RealmPortal(test, Map(80000010, 80000010));
        Character character = session.Player.Value.Character;

        Assert.That(origin.UsePortal(session, portal.Value.Id, ""), Is.True);

        Assert.Multiple(() => {
            Assert.That(session.Field, Is.SameAs(room));
            Assert.That(room.PortalRoom, Is.True);
            Assert.That(room.FieldType, Is.EqualTo(FieldType.Random));
            Assert.That(ChannelRules.CanChange(1, 2, false, false, room.FieldType == FieldType.Default), Is.False);
            Assert.That(character.ReturnMaps.Peek(), Is.EqualTo(Origin));
            Assert.That(character.ReturnPosition, Is.EqualTo(Spot));
        });

        QuestConditionWiringTests.ReadyFieldChange(test, origin);
        LeavePortal(room, session);
        Assert.That(room.UsePortal(session, 2, ""), Is.True);

        Assert.Multiple(() => {
            Assert.That(session.Field, Is.SameAs(origin));
            Assert.That(session.Player.Position, Is.EqualTo(Spot));
            Assert.That(character.ReturnPosition, Is.EqualTo(default(Vector3)));
        });
    }

    // A login on a room's map (the client closed, or the server restarted, in the room; no room of the map runs for a
    // login) goes to the return field, at the portal's spot (GameSession's login, as for a dungeon room's map). Before,
    // it entered a plain open field of the map, which saved the map itself as the return field and dropped the spot.
    [TestCaseSource(nameof(AllRoomMaps))]
    public void ALoginOnTheRoomMap_GoesToTheReturnField(int mapId, int enterReturnId) {
        var test = new TestGameSession();
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata>()));
        test.SetServerTable(new RoomRandomTable(new Dictionary<int, RandomRoomMetadata>(),
            RoomMaps.Select((room, index) => new RandomRoomFieldMetadata(index + 1, [room.MapId], 60_000, "", 0, false))
                .ToDictionary(room => room.Id)));

        IReadOnlySet<int> roomMaps = DungeonRoomMaps.WithRandomRooms(test.TableMetadata, test.ServerTableMetadata);

        Assert.Multiple(() => {
            Assert.That(FieldEntryRules.DungeonRoomMapWithoutRoom(mapId, roomMaps), Is.True);
            Assert.That(FieldEntryRules.DungeonRoomMapWithoutRoom(Origin, roomMaps), Is.False);
            Assert.That(FieldEntryRules.DungeonLoginReturnField(Origin, roomMaps, Constant.DefaultReturnMapId, _ => true), Is.EqualTo(Origin));
            // A return field that is the room's map itself (a GM warp into it saved it): the default field.
            Assert.That(FieldEntryRules.DungeonLoginReturnField(mapId, roomMaps, Constant.DefaultReturnMapId, _ => true),
                Is.EqualTo(Constant.DefaultReturnMapId));
        });
    }

    // An entry the room refuses (here: a room map the played client lacks, PrepareFieldInternal) keeps the return spot
    // the player had and gives the portal's place back: the player stays where it was, and the spot of an earlier
    // trip is not the portal's.
    [Test]
    public void ARefusedEntry_KeepsTheEarlierSpot() {
        var test = new TestGameSession();
        GameSession session = test.Start();
        MapMetadata roomMap = Map(80000010, 80000010);
        roomMap = roomMap with { Property = roomMap.Property with { NotInPlayedClient = true } };
        (FieldManager origin, _, FieldPortal portal) = RealmPortal(test, roomMap);
        Character character = session.Player.Value.Character;
        var earlier = new Vector3(5, 6, 7);
        character.ReturnPosition = earlier;

        Assert.That(origin.UsePortal(session, portal.Value.Id, ""), Is.False);

        Assert.Multiple(() => {
            Assert.That(session.Field, Is.SameAs(origin));
            Assert.That(character.ReturnPosition, Is.EqualTo(earlier));
            Assert.That(portal.RoomEntered, Is.EqualTo(0));
        });
    }

    // The room's clock (its roomdurationTick) runs out: the players go back to the portal's field at its spot, and the
    // room closes. Its expiry runs on the room's own thread, as UpdateLoop runs it (FieldExpiryDisposeTests).
    [Test]
    public void TheClockRunningOut_SendsThePlayerBackToTheSpot() {
        var test = new TestGameSession();
        GameSession session = test.Start();
        (FieldManager origin, FieldManager room, FieldPortal portal) = RealmPortal(test, Map(80000006, 80000006), durationTick: 60_000);
        Character character = session.Player.Value.Character;
        Assert.That(origin.UsePortal(session, portal.Value.Id, ""), Is.True);
        Assert.That(room.RoomTimer, Is.Not.Null);
        QuestConditionWiringTests.ReadyFieldChange(test, origin);
        // The player's client loaded the room (FieldManager.OnAddPlayer).
        room.Players[session.Player.ObjectId] = session.Player;
        ((ConcurrentDictionary<int, byte>) typeof(FieldManager).GetField("arriving", Any)!.GetValue(room)!).Clear();
        room.RoomTimer!.Update(1_000);

        Exception? threadError = null;
        var thread = new Thread(() => {
            try {
                room.RoomTimer.Update(61_001);
            } catch (Exception ex) {
                threadError = ex;
            }
        }) { IsBackground = true };
        // What the leave and the dispose read that the fixture's room does not set.
        typeof(FieldManager).GetField("<GameStorage>k__BackingField", Any)!.SetValue(room, test.Storage);
        typeof(FieldManager).GetField("<Rps>k__BackingField", Any)!.SetValue(room, new RpsMatchTable());
        typeof(FieldManager).GetField("<CoupleDance>k__BackingField", Any)!.SetValue(room, new CoupleDanceMatchTable());
        typeof(FieldManager).GetField("thread", Any)!.SetValue(room, thread);
        typeof(FieldManager).GetField("cancel", Any)!.SetValue(room, new CancellationTokenSource());
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(room, RuntimeHelpers.GetUninitializedObject(typeof(Navigation)));
        typeof(FieldManager).GetField("<DebugGraphicsContext>k__BackingField", Any)!.SetValue(room, new HeadlessGraphicsContext());
        thread.Start();

        Assert.That(thread.Join(5000), Is.True, "the room's thread ended");
        // The expiry closes the room from its own thread, so Dispose goes to the pool (it cannot join itself): the
        // room is closed when that task ends, after the thread did.
        Assert.That(SpinWait.SpinUntil(() => room.Disposed, 5000), Is.True, "the room closed");
        Assert.Multiple(() => {
            Assert.That(threadError, Is.Null);
            Assert.That(room.Disposed, Is.True);
            Assert.That(session.Field, Is.SameAs(origin));
            Assert.That(session.Player.Position, Is.EqualTo(Spot));
            Assert.That(character.ReturnPosition, Is.EqualTo(default(Vector3)));
        });
    }

    // The entry that would fill the room closes its portal; a refused one leaves it open. Before, the portal was
    // removed first, and nobody could take the place given back.
    [TestCase(true)]
    [TestCase(false)]
    public void TheLastPlace_ClosesThePortalOnlyWhenEntered(bool refused) {
        var test = new TestGameSession();
        GameSession session = test.Start();
        MapMetadata roomMap = Map(80000010, 80000010);
        roomMap = roomMap with { Property = roomMap.Property with { NotInPlayedClient = refused } };
        (FieldManager origin, _, FieldPortal portal) = RealmPortal(test, roomMap);

        bool entered = (bool) typeof(FieldManager).GetMethod("UseRoomPortal", Any)!.Invoke(origin, [session, portal, 1, true, 0, false])!;

        Assert.That(entered, Is.EqualTo(!refused));
        Assert.That(origin.TryGetPortal(portal.Value.Id, out _), Is.EqualTo(refused));
    }
}
