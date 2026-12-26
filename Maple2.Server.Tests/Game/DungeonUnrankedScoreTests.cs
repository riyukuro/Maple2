using System;
using System.Collections.Generic;
using Maple2.File.Ingest;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Manager.Field;
using Maple2.Tools;

namespace Maple2.Server.Tests.Game;

// The score of a clear (DungeonManager.UpdateRankScore): a room without missions keeps the result's Score at -1 and
// its best score unchanged, as retail evidence sends for normal rooms; a room with missions scores them.
public class DungeonUnrankedScoreTests {
    private const int Room = 25004001;
    private const int QuestId = 91000001;

    private TestGameSession test = null!;

    // A solo clear of a normal room (rank table 1), with a dungeon_rank quest started before it (any rank, the room).
    private Quest Clear(params DungeonMissionMetadata[] missions) => End(DungeonState.Clear, null, missions);

    // season: a season is on, its week ends on Fridays at 00:00.
    private Quest End(DungeonState state, DungeonRecord? before, DungeonMissionMetadata[] missions, bool season = false) {
        test = new TestGameSession();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, 90000301) with { GroupType = DungeonGroupType.normal };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
        test.SetTable(new DungeonConfigTable(new Dictionary<int, int>(),
            new Dictionary<int, DungeonMissionRankMetadata> { [1] = new(1, string.Empty, 100, []) }));
        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>>()));
        test.SetServerTable(new GlobalDropItemBoxTable(new Dictionary<int, Dictionary<int, IList<GlobalDropItemBoxTable.Group>>>(),
            new Dictionary<int, IList<GlobalDropItemBoxTable.Item>>()));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        if (season) {
            test.SetTable(new DungeonSeasonTable([new DungeonSeasonTable.Entry(6, new DateTime(2017, 8, 30), new DateTime(2999, 12, 31), 1000000, 0, 6, [])]));
        }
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
        if (before != null) {
            test.Session.Dungeon.Records[Room] = before;
        }
        test.TakeSent();

        ((DungeonFieldManager) test.Session.Field!).ChangeState(state);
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

    // A penalty mission starts at its full score.
    private static DungeonMissionMetadata[] Missions(short score) => [new DungeonMissionMetadata(1, default, [], 0, score, 1, IsPenaltyType: true)];

    private static long NextFriday() => new DateTimeOffset(WeeklyResetRules.NextStart(DateTime.Now)).ToUnixTimeSeconds();

    private (int Score, int Best, int LifetimeRecord, int Week, long WeekEnd, int Clears, int RankCount) Scores(Quest quest) {
        DungeonUserRecord user = test.Session.Dungeon.UserRecord!;
        DungeonRecord record = test.Session.Dungeon.Records[Room];
        return (user.Score, user.HighestScore, record.LifetimeRecord, record.CurrentRecord, record.CooldownTimestamp, record.TotalClears,
            (int) quest.Conditions[0].Counter);
    }

    private static DungeonRecord Scored(short best, short week, long weekEnd) =>
        new(Room) { LifetimeRecord = best, CurrentRecord = week, CooldownTimestamp = weekEnd };

    // The recorded global sessions: a failed run's score counts for the best and the week's best like a clear's, the week
    // ends on Friday 00:00, and the fail is no clear and no rank.
    [TestCase(80, 80, true, 80, 80)]
    [TestCase(80, 80, false, 80, 40)] // the week of the 80 is over
    [TestCase(20, 20, true, 40, 40)]
    [TestCase(-1, -1, false, 40, 40)]
    public void AGlobalFailKeepsItsScore(short best, short week, bool sameWeek, int bestAfter, int weekAfter) {
        if (!ClientVersion.IsGms2) Assert.Ignore("CLIENT_VERSION=12 needed");
        Quest quest = End(DungeonState.Fail, Scored(best, week, sameWeek ? NextFriday() : 1000), Missions(40), season: true);

        Assert.That(Scores(quest), Is.EqualTo((40, (int) best, bestAfter, weekAfter, NextFriday(), 0, 0)));
    }

    [Test]
    public void AGlobalClearKeepsTheWeeksScore() {
        if (!ClientVersion.IsGms2) Assert.Ignore("CLIENT_VERSION=12 needed");
        Quest quest = End(DungeonState.Clear, Scored(80, 80, 1000), Missions(40), season: true);

        Assert.That(Scores(quest), Is.EqualTo((40, 80, 80, 40, NextFriday(), 1, 1)));
    }

    // A room without missions: no score, but the week's end, at a clear and at a fail.
    [TestCase(DungeonState.Clear, 1)]
    [TestCase(DungeonState.Fail, 0)]
    public void AGlobalRoomWithoutMissionsGetsTheWeeksEndOnly(DungeonState state, int clears) {
        if (!ClientVersion.IsGms2) Assert.Ignore("CLIENT_VERSION=12 needed");
        Quest quest = End(state, null, [], season: true);

        Assert.That(Scores(quest), Is.EqualTo((-1, -1, -1, -1, NextFriday(), clears, 0)));
    }

    // The Korean version: a fail has no score, and only a season rank room keeps the week's.
    [TestCase(DungeonState.Clear, 40, 80, 1)]
    [TestCase(DungeonState.Fail, -1, 0, 0)]
    [KmsClientOnly] // the global servers' rule is another one, tested above
    public void AKoreanResultOfAnOrdinaryRoomKeepsNoWeek(DungeonState state, int score, int best, int clears) {
        Quest quest = End(state, Scored(80, 0, 0), Missions(40), season: true);

        Assert.That(Scores(quest), Is.EqualTo((score, best, 80, 0, 0L, clears, clears)));
    }
}
