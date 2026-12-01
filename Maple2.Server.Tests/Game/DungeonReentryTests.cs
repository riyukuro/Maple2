using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// A login on the saved map of a dungeon room (the client closed in the room): the channel's running rooms give back
// the room's lobby or field to a character that entered the room, which then takes up its own record of the run
// (missions, revivals); a room map with no running room of the character sends it to its return field. The steps
// GameSession.EnterServer takes for such a login: FindDungeonField, SetDungeon, then DungeonRoomMapWithoutRoom
// and DungeonLoginReturnField.
public class DungeonReentryTests {
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    private const int Room = 25004001;
    private const int LobbyMap = 90000301;
    private const int StageMap = 90000302;
    private const int ReturnMap = 2000062;
    private const int DefaultMap = 2000001;

    private TestGameSession test = null!;
    private FieldManager.Factory factory = null!;
    private DungeonFieldManager lobby = null!;
    private DungeonFieldManager stage = null!;

    [SetUp]
    public void Setup() {
        test = new TestGameSession();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, LobbyMap) with {
            GroupType = DungeonGroupType.normal,
            FieldIds = [LobbyMap, StageMap],
            UserMissions = [1],
            Limit = TestGameSession.DungeonRoom(Room, LobbyMap).Limit with { MaxRevivalCount = 3 },
        };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
        test.SetTable(new DungeonMissionTable(new Dictionary<int, DungeonMissionMetadata> {
            [1] = new(1, default, [], 0, 40, 1, IsPenaltyType: true),
        }));
        test.Start();
        test.EnterDungeon(room);
        lobby = (DungeonFieldManager) test.Session.Field!;
        typeof(FieldManager).GetField("<RoomId>k__BackingField", Any)!.SetValue(lobby, 7);
        stage = test.AddRoomField(StageMap);
        // The run so far: the character's record in the room, with a revival used.
        test.Session.Dungeon.SetDungeon(lobby);
        test.Session.Dungeon.UserRecord!.RevivalCount = 1;

        factory = (FieldManager.Factory) RuntimeHelpers.GetUninitializedObject(typeof(FieldManager.Factory));
        var dungeons = new ConcurrentDictionary<int, DungeonFieldManager> { [lobby.RoomId] = lobby };
        typeof(FieldManager.Factory).GetField("dungeons", Any)!.SetValue(factory, dungeons);
    }

    // The client closed: the session's dungeon state is gone; the room keeps the record.
    private void Relog() {
        typeof(Maple2.Server.Game.Manager.DungeonManager).GetField("<Lobby>k__BackingField", Any)!.SetValue(test.Session.Dungeon, null);
        test.Session.Dungeon.UserRecord = null;
    }

    [Test]
    public void ALoginInTheRoomsFieldRejoinsTheRunWithItsRecord() {
        DungeonUserRecord run = test.Session.Dungeon.UserRecord!;
        var missions = new Dictionary<int, DungeonMission>(run.Missions);
        Relog();

        DungeonFieldManager? rejoined = factory.FindDungeonField(test.CharacterId, StageMap);
        Assert.That(rejoined, Is.SameAs(stage));
        test.Session.Dungeon.SetDungeon(rejoined!.Lobby ?? rejoined);

        Assert.That(test.Session.Dungeon.Lobby, Is.SameAs(lobby));
        Assert.That(test.Session.Dungeon.UserRecord, Is.SameAs(run));
        Assert.That(test.Session.Dungeon.UserRecord!.RevivalCount, Is.EqualTo(1));
        Assert.That(test.Session.Dungeon.UserRecord.Missions.Keys, Is.EqualTo(new[] { 1 }));
        Assert.That(test.Session.Dungeon.UserRecord.Missions[1], Is.SameAs(missions[1]));
    }

    [Test]
    public void ALoginInTheRoomsLobbyRejoinsTheLobby() {
        Relog();

        Assert.That(factory.FindDungeonField(test.CharacterId, LobbyMap), Is.SameAs(lobby));
    }

    // Another character on the same map (it never entered this room) gets no room field; the map is then a room map
    // with no room of its own, so it goes to its return field.
    [Test]
    public void ACharacterThatDidNotEnterTheRoomGoesToItsReturnField() {
        Assert.That(factory.FindDungeonField(test.CharacterId + 1, StageMap), Is.Null);

        IReadOnlySet<int> roomMaps = DungeonRoomMaps.All(test.TableMetadata);
        Assert.That(FieldEntryRules.DungeonRoomMapWithoutRoom(StageMap, roomMaps), Is.True);
        Assert.That(FieldEntryRules.DungeonLoginReturnField(ReturnMap, roomMaps, DefaultMap, _ => true), Is.EqualTo(ReturnMap));
    }

    // A room that closed (a restart, or the room ended) is not rejoined.
    [Test]
    public void AClosedRoomIsNotRejoined() {
        typeof(FieldManager).GetProperty(nameof(FieldManager.Disposed))!.SetValue(lobby, true);
        Relog();

        Assert.That(factory.FindDungeonField(test.CharacterId, StageMap), Is.Null);
        Assert.That(factory.FindDungeonField(test.CharacterId, LobbyMap), Is.Null);
    }

    // A return field that is itself a room map (a plain entry of one saved it) is not used: the default field.
    [Test]
    public void AReturnFieldThatIsARoomMapGivesTheDefault() {
        IReadOnlySet<int> roomMaps = DungeonRoomMaps.All(test.TableMetadata);

        Assert.That(FieldEntryRules.DungeonLoginReturnField(LobbyMap, roomMaps, DefaultMap, _ => true), Is.EqualTo(DefaultMap));
    }
}
