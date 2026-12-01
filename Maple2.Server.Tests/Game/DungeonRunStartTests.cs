using System;
using System.Collections.Generic;
using Maple2.Model.Enum;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;

namespace Maple2.Server.Tests.Game;

// The run's start (DungeonRoomRecord.StartTick, read for the play time and the result's seconds): the first entry
// into one of the room's fields starts it, also a warp straight into a field without the lobby's enter button.
public class DungeonRunStartTests {
    private const int Room = 90000300;
    private const int LobbyMap = 90000301;
    private const int RoomMap = 90000302;

    private TestGameSession test = null!;
    private DungeonRoomRecord record = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, LobbyMap) with { FieldIds = [RoomMap] };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
        test.SetTable(new InsigniaTable(new Dictionary<int, InsigniaTable.Entry>()));
        record = test.EnterDungeon(room);
        FieldEntryTests.Prepare(test.Session);
    }

    private void Enter(DungeonFieldManager field) {
        FieldEntryTests.Complete(field);
        test.Session.Field = field;
        field.OnAddPlayer(test.Session.Player);
    }

    [Test]
    public void AWarpIntoARoomFieldStartsTheRun() {
        DungeonFieldManager field = test.AddRoomField(RoomMap);
        long before = Environment.TickCount64;

        Enter(field);

        Assert.That(record.StartTick, Is.GreaterThanOrEqualTo(before));
    }

    [Test]
    public void ALaterEntryKeepsTheStart() {
        DungeonFieldManager field = test.AddRoomField(RoomMap);
        record.StartTick = 1234;

        Enter(field);

        Assert.That(record.StartTick, Is.EqualTo(1234));
    }

    [Test]
    public void TheLobbyDoesNotStartTheRun() {
        Enter((DungeonFieldManager) test.Session.Field!);

        Assert.That(record.StartTick, Is.EqualTo(0));
    }
}
