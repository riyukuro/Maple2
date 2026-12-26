using System.Collections.Generic;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;

namespace Maple2.Server.Tests.Game;

// The quest conditions of a veteran's clear with a rookie, from the CN and JP event rows (no KR or NA quest uses these
// two types), through DungeonFieldManager.ChangeState.
public class DungeonHelperConditionTests {
    private const int Room = 90000300;

    // 89010083 (dungeon_help_beginner, value 3, "a newbie and a veteran clear a dungeon together 3 times") and 89010141
    // (dungeon_help_beginner_helper, value 2, "clear a dungeon with a newbie adventurer 2 times"): a veteran that clears
    // the room with a rookie counts both; the rookie counts dungeon_help_beginner only (89010171 "ask for help or clear
    // with a newbie"); a veteran that clears with another veteran counts neither.
    [TestCase(true, 1)]
    [TestCase(false, 0)]
    public void Helper_89010141_AVeteransClearWithARookie(bool otherIsRookie, int counted) {
        var veteran = new TestGameSession();
        var other = new TestGameSession(veteran.Options);
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, 90000301) with { GroupType = DungeonGroupType.normal };
        foreach (TestGameSession test in new[] { veteran, other }) {
            test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
            test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>>()));
            test.SetServerTable(new GlobalDropItemBoxTable(new Dictionary<int, Dictionary<int, IList<GlobalDropItemBoxTable.Group>>>(),
                new Dictionary<int, IList<GlobalDropItemBoxTable.Item>>()));
            test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
            test.Start();
        }
        Quest Watch(TestGameSession test, int id, ConditionType type) => test.StartQuest(TestGameSession.QuestData(id) with {
            Conditions = [new ConditionMetadata(type, 1, null, null)],
        });
        Quest veteranBeginner = Watch(veteran, 91000001, ConditionType.dungeon_help_beginner);
        Quest veteranHelper = Watch(veteran, 91000002, ConditionType.dungeon_help_beginner_helper);
        Quest otherBeginner = Watch(other, 91000001, ConditionType.dungeon_help_beginner);
        Quest otherHelper = Watch(other, 91000002, ConditionType.dungeon_help_beginner_helper);
        DungeonRoomRecord record = veteran.EnterDungeon(room);
        veteran.Session.Dungeon.Records[Room] = new DungeonRecord(Room) { Flag = DungeonRecordFlag.Veteran, TotalClears = TestGameSession.HelperClears };
        var field = (DungeonFieldManager) veteran.Session.Field!;
        other.Session.Field = field;
        field.Players[other.Session.Player.ObjectId + 1000] = other.Session.Player;
        other.Session.Dungeon.Metadata = room;
        other.Session.Dungeon.UserRecord = new DungeonUserRecord(room.Id, other.CharacterId);
        if (!otherIsRookie) {
            other.Session.Dungeon.Records[Room] = new DungeonRecord(Room) { Flag = DungeonRecordFlag.Veteran, TotalClears = TestGameSession.HelperClears };
        }
        record.UserResults[veteran.CharacterId] = veteran.Session.Dungeon.UserRecord!;
        record.UserResults[other.CharacterId] = other.Session.Dungeon.UserRecord;

        field.ChangeState(DungeonState.Clear);

        Assert.Multiple(() => {
            Assert.That((veteranBeginner.Conditions[0].Counter, veteranHelper.Conditions[0].Counter), Is.EqualTo((counted, counted)));
            Assert.That((otherBeginner.Conditions[0].Counter, otherHelper.Conditions[0].Counter), Is.EqualTo((counted, 0)));
        });
    }
}
