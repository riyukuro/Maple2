using System.Collections.Generic;
using Maple2.File.Ingest;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;

namespace Maple2.Server.Tests.Game;

// The score of a clear (DungeonManager.UpdateRankScore): a room without missions keeps the result's Score at -1 and
// its best score unchanged, as retail evidence sends for normal rooms; a room with missions scores them.
public class DungeonUnrankedScoreTests {
    private const int Room = 25004001;
    private const int QuestId = 91000001;

    private TestGameSession test = null!;

    // A solo clear of a normal room (rank table 1), with a dungeon_rank quest started before it (any rank, the room).
    private Quest Clear(params DungeonMissionMetadata[] missions) {
        test = new TestGameSession();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, 90000301) with { GroupType = DungeonGroupType.normal };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
        test.SetTable(new DungeonConfigTable(new Dictionary<int, int>(),
            new Dictionary<int, DungeonMissionRankMetadata> { [1] = new(1, string.Empty, 100, []) }));
        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>>()));
        test.SetServerTable(new GlobalDropItemBoxTable(new Dictionary<int, Dictionary<int, IList<GlobalDropItemBoxTable.Group>>>(),
            new Dictionary<int, IList<GlobalDropItemBoxTable.Item>>()));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        test.Start();
        Quest quest = test.StartQuest(TestGameSession.QuestData(QuestId) with {
            Conditions = [new ConditionMetadata(ConditionType.dungeon_rank, 1, new[] { Room.ToString() }.ConvertCodes(),
                new[] { "0" }.ConvertCodes())],
        });
        DungeonRoomRecord record = test.EnterDungeon(room);
        DungeonUserRecord user = test.Session.Dungeon.UserRecord!;
        foreach (DungeonMissionMetadata mission in missions) {
            user.Missions[mission.Id] = new DungeonMission(mission, isUserMission: true);
        }
        record.UserResults[test.CharacterId] = user;
        test.TakeSent();

        ((DungeonFieldManager) test.Session.Field!).ChangeState(DungeonState.Clear);
        return quest;
    }

    [Test]
    public void ARoomWithoutMissionsKeepsTheScoreUnset() {
        Quest quest = Clear();
        DungeonUserRecord user = test.Session.Dungeon.UserRecord!;

        Assert.That((user.Score, user.HighestScore, (int) test.Session.Dungeon.Records[Room].LifetimeRecord, (int) quest.Conditions[0].Counter),
            Is.EqualTo((-1, -1, -1, 0)));
    }

    [Test]
    public void ARoomWithMissionsScoresThem() {
        // A penalty mission starts at its full score.
        Quest quest = Clear(new DungeonMissionMetadata(1, default, [], 0, 40, 1, IsPenaltyType: true));
        DungeonUserRecord user = test.Session.Dungeon.UserRecord!;

        Assert.That((user.Score, user.HighestScore, (int) test.Session.Dungeon.Records[Room].LifetimeRecord, (int) quest.Conditions[0].Counter),
            Is.EqualTo((40, -1, 40, 1)));
    }
}
