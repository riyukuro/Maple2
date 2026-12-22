using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game;

// The trophy conditions that the managers and handlers report, driven through the real code on a TestGameSession:
// each counts once where it should and not where it should not. The trophy, quest, dungeon and map ids are made up.
public class TrophyWiringTests {
    private const int Trophy = 90000001;
    private const int OtherTrophy = 90000002;
    private const int Town = 90000100;

    private TestGameSession test = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
    }

    private GameSession Start(params AchievementMetadata[] trophies) {
        test.AddAchievement(trophies);
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(Town));
        test.TakeSent();
        return session;
    }

    private static long Goal => 1000;

    // The config a logged-in session holds (an item grade's claim stores it with the claimed grade).
    private void LoadConfig(GameSession session) {
        test.SetTable(new JobTable(new Dictionary<JobCode, JobTable.Entry> {
            [JobCode.Newbie] = new(new JobTable.Tutorial(0, 0, 0, [], [], [], []), new Dictionary<SkillRank, JobTable.Skill[]> {
                [SkillRank.Basic] = [], [SkillRank.Awakening] = [],
            }, []),
        }));
        test.SetTable(new PrestigeLevelRewardTable(new Dictionary<int, PrestigeLevelRewardMetadata>()));
        using Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context();
        session.Config = new Maple2.Server.Game.Manager.ConfigManager(db, session);
        test.TakeSent();
    }

    private List<SendOp> Sent() {
        List<SendOp> ops = test.TakeSentOps();
        Assert.That(test.Errors, Is.Empty);
        return ops;
    }

    #region killcount
    [Test]
    public void KillStreak_ReportsItsLengthAndKeepsTheLongest() {
        GameSession session = Start(TestGameSession.Trophy(Trophy, ConditionType.killcount, [Goal]));
        session.Player.Value.Character.Level = 10;

        session.Exp.OnKill(10, 1000);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.Achieve }));
        session.Exp.OnKill(10, 2000);
        session.Exp.OnKill(10, 3000);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(3));
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.Achieve, SendOp.Achieve }));

        // A kill after the streak's time starts a new streak: nothing is sent until it passes the longest one.
        session.Exp.OnKill(10, 60000);
        session.Exp.OnKill(10, 61000);
        session.Exp.OnKill(10, 62000);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(3));
        Assert.That(Sent(), Is.Empty);
        session.Exp.OnKill(10, 63000);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(4));
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.Achieve }));
    }
    #endregion

    #region use_merat
    [Test]
    public void Meret_SpentCountsAndGainedDoesNot() {
        GameSession session = Start(TestGameSession.Trophy(Trophy, ConditionType.use_merat, [Goal]));

        session.Currency.Meret += 500;
        Assert.That(test.TrophyCounter(Trophy), Is.Null);
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.Meret }));

        session.Currency.Meret -= 120;
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(120));
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.Meret, SendOp.Achieve }));

        session.Currency.Meret -= 30;
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(150));
        // Setting the same amount spends nothing.
        session.Currency.Meret = session.Currency.Meret;
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(150));
    }
    #endregion

    #region hero_achieve_grade and locked
    [Test]
    public void TrophyGrade_CountsForTheTrophiesOfTheCodeRange() {
        // The hero trophy counts the grades of trophies 90000010-90000019.
        GameSession session = Start(
            TestGameSession.Trophy(Trophy, ConditionType.hero_achieve_grade, [Goal], codeRange: (90000010, 90000019)),
            TestGameSession.Trophy(90000010, ConditionType.use_merat, [10, 20, 1000]),
            TestGameSession.Trophy(90000020, ConditionType.home_goto, [1, 1000]));
        session.Currency.Meret = 10000;
        test.TakeSent();

        // One grade of a trophy in the range.
        session.Currency.Meret -= 10;
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        // No grade: nothing.
        session.Currency.Meret -= 1;
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        // The second grade.
        session.Currency.Meret -= 9;
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(2));
        // A grade of a trophy outside the range.
        session.ConditionUpdate(ConditionType.home_goto);
        Assert.That(test.TrophyCounter(90000020), Is.EqualTo(1));
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(2));
        Assert.That(test.Errors, Is.Empty);
    }

    [Test]
    public void TrophyGrade_TwoGradesAtOnceCountTwo() {
        GameSession session = Start(
            TestGameSession.Trophy(Trophy, ConditionType.hero_achieve_grade, [Goal], codeRange: (90000010, 90000019)),
            TestGameSession.Trophy(90000010, ConditionType.use_merat, [10, 20, 1000]));
        session.Currency.Meret = 10000;

        session.Currency.Meret -= 25;
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(2));
        Assert.That(test.Errors, Is.Empty);
    }

    [Test]
    public void LockedTrophy_IsNotCounted() {
        GameSession session = Start(
            TestGameSession.Trophy(Trophy, ConditionType.use_merat, [Goal], locked: true),
            TestGameSession.Trophy(OtherTrophy, ConditionType.use_merat, [Goal]));
        session.Currency.Meret = 100;
        test.TakeSent();

        session.Currency.Meret -= 40;
        Assert.That(test.TrophyCounter(Trophy), Is.Null);
        Assert.That(test.TrophyCounter(OtherTrophy), Is.EqualTo(40));
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.Meret, SendOp.Achieve }));
    }
    #endregion

    #region home_goto
    private HomeHandler HomeHandler() => new() { MapMetadataStorage = test.MapMetadata, World = test.World };

    private static Maple2.PacketLib.Tools.ByteReader Warp(int? template = null) => TestGameSession.Packet(writer => {
        writer.WriteByte(3);
        if (template != null) {
            writer.WriteInt(template.Value);
        }
    });

    private GameSession StartWithHome(params AchievementMetadata[] trophies) {
        GameSession session = Start(trophies);
        session.Player.Value.Home.Indoor.Name = "home";
        return session;
    }

    [Test]
    public void HomeWarp_CountsOnceBeforeTheMove() {
        GameSession session = StartWithHome(TestGameSession.Trophy(Trophy, ConditionType.home_goto, [Goal]));

        HomeHandler().Handle(session, Warp());
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.Achieve, SendOp.GameToGame }));
        Assert.That(test.World.Moves, Has.Count.EqualTo(1));
        Assert.That(test.World.Moves[0].MapId, Is.EqualTo(Constant.DefaultHomeMapId));
        Assert.That(test.World.Moves[0].OwnerId, Is.EqualTo(test.AccountId));
    }

    [Test]
    public void HomeWarp_RefusedByTheWorldCountsNothing() {
        GameSession session = StartWithHome(TestGameSession.Trophy(Trophy, ConditionType.home_goto, [Goal]));
        test.World.MoveAddress = "";

        HomeHandler().Handle(session, Warp());
        Assert.That(test.TrophyCounter(Trophy), Is.Null);
        Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.GameToGame }));
        Assert.That(test.Errors, Has.Count.EqualTo(1));
    }

    [Test]
    public void HomeWarp_FromAMapThatForbidsItCountsNothing() {
        GameSession session = StartWithHome(TestGameSession.Trophy(Trophy, ConditionType.home_goto, [Goal]));
        test.EnterMap(TestGameSession.Map(Town, homeReturnable: false));

        HomeHandler().Handle(session, Warp());
        Assert.That(test.TrophyCounter(Trophy), Is.Null);
        Assert.That(test.World.Moves, Is.Empty);
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.Notice }));
    }

    [Test]
    public void HomeWarp_FromTheHomeCountsNothing() {
        GameSession session = StartWithHome(TestGameSession.Trophy(Trophy, ConditionType.home_goto, [Goal]));
        test.EnterHome();

        HomeHandler().Handle(session, Warp());
        Assert.That(test.TrophyCounter(Trophy), Is.Null);
        Assert.That(test.World.Moves, Is.Empty);
    }

    [Test]
    public void HomeWarp_ToAMapThePlayedClientLacksCountsNothing() {
        GameSession session = StartWithHome(TestGameSession.Trophy(Trophy, ConditionType.home_goto, [Goal]));
        test.AddMap(TestGameSession.Map(Constant.DefaultHomeMapId, notInPlayedClient: true));

        HomeHandler().Handle(session, Warp());
        Assert.That(test.TrophyCounter(Trophy), Is.Null);
        Assert.That(test.World.Moves, Is.Empty);
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.Notice }));
    }

    // The first warp makes the home: its level 1 is the first interior_level report and goes to the client, then the
    // move counts.
    [Test]
    public void HomeWarp_FirstTimeMakesTheHomeAndCountsBoth() {
        GameSession session = Start(
            TestGameSession.Trophy(Trophy, ConditionType.home_goto, [Goal]),
            TestGameSession.Trophy(OtherTrophy, ConditionType.interior_level, [Goal]));
        Assert.That(session.Player.Value.Home.Indoor.Name, Is.Empty);

        HomeHandler().Handle(session, Warp(template: -1));
        Assert.That(session.Player.Value.Home.Indoor.Name, Is.Not.Empty);
        Assert.That(test.TrophyCounter(OtherTrophy), Is.EqualTo(1));
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.Achieve, SendOp.ResponseCube, SendOp.Achieve, SendOp.GameToGame }));

        // The home exists now: a second warp reports no level again.
        HomeHandler().Handle(session, Warp());
        Assert.That(test.TrophyCounter(OtherTrophy), Is.EqualTo(1));
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(2));
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.Achieve, SendOp.GameToGame }));
    }

    // Row 1 goes home; its guide quest is held, so the guide window offers it (QuestRules.GuideOffered).
    private QuestHandler GuideHandler() {
        const int guideQuest = 90000300;
        test.Session.QuestMetadata.GetQuests();
        QuestMetadata quest = TestGameSession.QuestData(guideQuest);
        test.Register(quest);
        test.StartQuest(quest);
        test.SetTable(new LearningQuestTable(new Dictionary<int, LearningQuestTable.Entry> {
            [1] = new(0, 0, guideQuest, 0, Constant.DefaultHomeMapId, 0),
        }));
        return new QuestHandler { TableMetadata = test.TableMetadata, ServerTableMetadata = test.ServerTableMetadata };
    }

    private static Maple2.PacketLib.Tools.ByteReader Guide(int id) => TestGameSession.Packet(writer => {
        writer.WriteByte(16);
        writer.WriteInt(id);
    });

    [Test]
    public void GuideGoHome_CountsFromElsewhere() {
        GameSession session = StartWithHome(TestGameSession.Trophy(Trophy, ConditionType.home_goto, [Goal]));

        GuideHandler().Handle(session, Guide(1));
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.Achieve, SendOp.GameToGame }));
        Assert.That(test.World.Moves[0].OwnerId, Is.EqualTo(test.AccountId));
    }

    [Test]
    public void GuideGoHome_InTheOwnHomeCountsNothing() {
        GameSession session = StartWithHome(TestGameSession.Trophy(Trophy, ConditionType.home_goto, [Goal]));
        test.EnterHome();

        GuideHandler().Handle(session, Guide(1));
        Assert.That(test.TrophyCounter(Trophy), Is.Null);
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.GameToGame }));
    }

    [Test]
    public void GuideGoHome_RefusedByTheWorldCountsNothing() {
        GameSession session = StartWithHome(TestGameSession.Trophy(Trophy, ConditionType.home_goto, [Goal]));
        test.World.MoveAddress = "";

        GuideHandler().Handle(session, Guide(1));
        Assert.That(test.TrophyCounter(Trophy), Is.Null);
        Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.GameToGame }));
        Assert.That(test.Errors, Has.Count.EqualTo(1));
    }

    [Test]
    public void GuideOfAnUnknownRow_DoesNothing() {
        GameSession session = StartWithHome(TestGameSession.Trophy(Trophy, ConditionType.home_goto, [Goal]));

        GuideHandler().Handle(session, Guide(2));
        Assert.That(test.TrophyCounter(Trophy), Is.Null);
        Assert.That(test.World.Moves, Is.Empty);
    }
    #endregion

    #region dungeon_first_clear
    private const int Dungeon = 90000200;

    private GameSession StartWithDungeon(DungeonGroupType group = DungeonGroupType.normal, int rewardCount = 10) {
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Dungeon, 90000201, rewardCount) with { GroupType = group };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Dungeon] = room }));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        GameSession session = Start(
            TestGameSession.Trophy(Trophy, ConditionType.dungeon_first_clear, [Goal], codes: [Dungeon]),
            TestGameSession.Trophy(OtherTrophy, ConditionType.dungeon_first_clear, [Goal], codes: [Dungeon + 1]));
        test.EnterDungeon(room).State = DungeonState.Clear;
        test.TakeSent();
        return session;
    }

    [Test]
    public void DungeonClear_FirstCountsAndSecondDoesNot() {
        GameSession session = StartWithDungeon();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        session.Dungeon.CompleteDungeon(now);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(test.TrophyCounter(OtherTrophy), Is.Null);
        List<SendOp> ops = Sent();
        // The trophy update follows the record update.
        Assert.That(ops[ops.IndexOf(SendOp.Achieve) - 1], Is.EqualTo(SendOp.RoomDungeon));
        Assert.That(ops.Count(op => op == SendOp.Achieve), Is.EqualTo(1));

        test.EnterDungeon(session.Dungeon.Metadata!).State = DungeonState.Clear;
        session.Dungeon.CompleteDungeon(now + 60);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(Sent(), Has.No.Member(SendOp.Achieve));
    }

    [Test]
    public void DungeonFail_CountsNothing() {
        GameSession session = StartWithDungeon();
        test.EnterDungeon(session.Dungeon.Metadata!).State = DungeonState.Fail;

        session.Dungeon.FailDungeon();
        Assert.That(test.TrophyCounter(Trophy), Is.Null);
        Assert.That(Sent(), Has.No.Member(SendOp.Achieve));
    }

    // A clear without a reward count left is not recorded as a clear, so it is not a first clear either.
    [Test]
    public void DungeonClear_WithoutARewardCountCountsNothing() {
        GameSession session = StartWithDungeon(rewardCount: 0);

        session.Dungeon.CompleteDungeon(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Assert.That(test.TrophyCounter(Trophy), Is.Null);
        Assert.That(test.Errors, Is.Empty);
    }
    #endregion

    #region quest_revise_achieve
    private const int QuestId = 90000300;

    [Test]
    public void QuestComplete_CountsForTheQuestsOfTheCode() {
        test.SetTable(new ChangeJobTable(new Dictionary<Job, ChangeJobMetadata>()));
        test.SetTable(new ChapterBookTable(new Dictionary<int, ChapterBookTable.Entry>()));
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType>()));
        GameSession session = Start(TestGameSession.Trophy(Trophy, ConditionType.quest_revise_achieve, [Goal], codes: [QuestId, QuestId + 1]));
        Quest listed = test.StartQuest(TestGameSession.QuestData(QuestId));
        Quest unlisted = test.StartQuest(TestGameSession.QuestData(QuestId + 2));

        Assert.That(session.Quest.Complete(unlisted), Is.True);
        Assert.That(test.TrophyCounter(Trophy), Is.Null);
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.Quest }));

        Assert.That(session.Quest.Complete(listed), Is.True);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        // The quest's own packet first, as KMS2 sends it.
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.Quest, SendOp.Achieve }));

        // A completed quest is not completed again.
        Assert.That(session.Quest.Complete(listed), Is.False);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(Sent(), Is.Empty);
    }
    #endregion

    #region revise_achieve_multi_grade and hero_achieve (a grade of the code's trophies)
    // KR 22200452: revise_achieve_multi_grade codes 22200188 and 22200189 (three grades each), target grade 2, value
    // 2. Quest 71000004: hero_achieve code 22100001, target grade 2, value 1. Each counts when a trophy of its code
    // earns the target grade: the grade just earned, not the next one.
    private static AchievementMetadata GradeTrophy(int id, ConditionType type, long value, int[] codes, int grade) =>
        new(id, $"{id}", false, AchievementCategory.Life, [], new Dictionary<int, AchievementMetadataGrade> {
            [1] = new(1, new ConditionMetadata(type, value, new ConditionMetadata.Parameters(Integers: codes),
                new ConditionMetadata.Parameters(Integers: [grade])), null),
        }, false);

    [Test]
    public void ReviseAchieveMultiGrade_22200452_TheSecondGradeOfBoth() {
        const int first = 22200188, second = 22200189, multi = 22200452, hero = 22200453;
        GameSession session = Start(TestGameSession.Trophy(first, ConditionType.use_merat, [100, 200, 300]),
            TestGameSession.Trophy(second, ConditionType.use_merat, [100, 200, 300]),
            GradeTrophy(multi, ConditionType.revise_achieve_multi_grade, 2, [first, second], 2),
            GradeTrophy(hero, ConditionType.hero_achieve, 1, [first], 2));
        session.Currency.Meret += 1000;

        session.Currency.Meret -= 100; // grade 1 of both
        Assert.That((test.TrophyCounter(multi), test.TrophyCounter(hero)), Is.EqualTo(((long?) null, (long?) null)));
        session.Currency.Meret -= 100; // grade 2 of both
        Assert.That((test.TrophyCounter(multi), test.TrophyCounter(hero)), Is.EqualTo(((long?) 2, (long?) 1)));
        session.Currency.Meret -= 100; // grade 3 of both
        Assert.That(test.Errors, Is.Empty);
        Assert.That((test.TrophyCounter(multi), test.TrophyCounter(hero)), Is.EqualTo(((long?) 2, (long?) 1)));
    }
    #endregion

    #region interior_level and interior_exp_offset
    private const int LevelTrophy = 90000401;
    private const int ExpTrophy = 90000402;

    private RequestCubeHandler CubeHandler() => new() { TableMetadata = test.TableMetadata };

    private static Maple2.PacketLib.Tools.ByteReader CheckIn() => TestGameSession.Packet(writer => writer.WriteByte(40));

    // A home at level 1 whose plot holds a bed (decoration score 50... see InteriorPointRules) when furnished.
    private (GameSession Session, Plot Plot) StartInHome(bool furnished) {
        // One reward row a bed's score reaches (the check-in takes the highest row above 0 at or below the score and needs
        // a box, InteriorRewardRules.RewardPoint); the box has no drops here.
        test.SetTable(new UgcHousingPointRewardTable(new Dictionary<int, UgcHousingPointRewardTable.Entry> {
            [0] = new(0, 330000925),
            [1] = new(1, 330000925),
        }));
        // Level 2 at 40 exp, level 3 at 1000.
        test.SetTable(new MasteryUgcHousingTable(new Dictionary<int, MasteryUgcHousingTable.Entry> {
            [1] = new(1, 0, 0),
            [2] = new(2, 40, 0),
            [3] = new(3, 1000, 0),
        }));
        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>>()));
        GameSession session = Start(
            TestGameSession.Trophy(LevelTrophy, ConditionType.interior_level, [Goal]),
            TestGameSession.Trophy(ExpTrophy, ConditionType.interior_exp_offset, [Goal]));
        session.Housing.InitNewHome("home", null);
        Plot plot = test.EnterHome();
        if (furnished) {
            ItemMetadata bed = TestGameSession.Metadata(50100001) with { Housing = new ItemMetadataHousing(0, 0, 0, HousingCategory.Bed, false) };
            plot.Cubes[new Maple2.Model.Common.Vector3B(1, 1, 1)] = new PlotCube(bed, 1) { Type = PlotCube.CubeType.Default };
        }
        test.TakeSent();
        return (session, plot);
    }

    [Test]
    public void HomeCreation_ReportsLevelOne() {
        (GameSession _, Plot _) = StartInHome(furnished: false);
        Assert.That(test.TrophyCounter(LevelTrophy), Is.EqualTo(1));
        Assert.That(test.TrophyCounter(ExpTrophy), Is.Null);
    }

    [Test]
    public void CheckIn_ReportsTheExpThenTheLevelOnceADay() {
        (GameSession session, Plot plot) = StartInHome(furnished: true);
        int score = Maple2.Server.Game.Manager.HousingManager.DecorationScore(plot);
        Assert.That(score, Is.GreaterThanOrEqualTo(40).And.LessThan(1000));

        CubeHandler().Handle(session, CheckIn());
        Assert.That(session.Player.Value.Home.DecorationLevel, Is.EqualTo(2));
        Assert.That(test.TrophyCounter(ExpTrophy), Is.EqualTo(score));
        Assert.That(test.TrophyCounter(LevelTrophy), Is.EqualTo(2));
        // The check-in answer, then the exp trophy, then the level trophy.
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.ResponseCube, SendOp.Achieve, SendOp.Achieve }));

        // The same day: no second check-in, only its refusal (ResponseCube 0x28, cant_take_interior_gift_more).
        CubeHandler().Handle(session, CheckIn());
        Assert.That(test.TrophyCounter(ExpTrophy), Is.EqualTo(score));
        Assert.That(test.TrophyCounter(LevelTrophy), Is.EqualTo(2));
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.ResponseCube }));

        // The next day (the daily reset clears the timestamp): exp again, the level is unchanged and not sent.
        session.Player.Value.Home.DecorationRewardTimestamp = 0;
        CubeHandler().Handle(session, CheckIn());
        Assert.That(session.Player.Value.Home.DecorationLevel, Is.EqualTo(2));
        Assert.That(test.TrophyCounter(ExpTrophy), Is.EqualTo(score * 2));
        Assert.That(test.TrophyCounter(LevelTrophy), Is.EqualTo(2));
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.ResponseCube, SendOp.Achieve }));
    }

    // An empty home scores 0, which reaches only the housingPoint 0 row that is never taken: the check-in is refused
    // (ResponseCube 0x28, take_interior_gift_fail_from_db), the day stays open and nothing is counted.
    [Test]
    public void CheckIn_OfAnEmptyHomeCountsNoExp() {
        (GameSession session, Plot _) = StartInHome(furnished: false);

        CubeHandler().Handle(session, CheckIn());
        Assert.That(session.Player.Value.Home.DecorationRewardTimestamp, Is.Zero);
        Assert.That(test.TrophyCounter(ExpTrophy), Is.Null);
        Assert.That(test.TrophyCounter(LevelTrophy), Is.EqualTo(1));
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.ResponseCube }));
    }

    [Test]
    public void CheckIn_InAnotherPlayersPlotCountsNothing() {
        (GameSession session, Plot plot) = StartInHome(furnished: true);
        plot.OwnerId = test.AccountId + 1;

        CubeHandler().Handle(session, CheckIn());
        Assert.That(session.Player.Value.Home.DecorationRewardTimestamp, Is.Zero);
        Assert.That(test.TrophyCounter(ExpTrophy), Is.Null);
        Assert.That(test.TrophyCounter(LevelTrophy), Is.EqualTo(1));
    }

    [Test]
    public void CheckIn_OutsideTheHomeCountsNothing() {
        (GameSession session, Plot _) = StartInHome(furnished: true);
        test.EnterMap(TestGameSession.Map(Town));

        CubeHandler().Handle(session, CheckIn());
        Assert.That(session.Player.Value.Home.DecorationRewardTimestamp, Is.Zero);
        Assert.That(test.TrophyCounter(ExpTrophy), Is.Null);
    }

    [TestCase("")]
    [TestCase("   ")]
    public void HomeName_EmptyIsRefused(string name) {
        (GameSession session, Plot _) = StartInHome(furnished: false);

        session.Housing.SetName(name);
        Assert.That(session.Player.Value.Home.Indoor.Name, Is.EqualTo("home"));
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.ResponseCube }));
    }
    #endregion

    #region minigame_clear, play_rps
    [Test]
    public void MiniGameClear_CountsForTheTrophyOfItsField() {
        GameSession session = Start(
            TestGameSession.Trophy(Trophy, ConditionType.minigame_clear, [Goal], codes: [61000006]),
            TestGameSession.Trophy(OtherTrophy, ConditionType.minigame_clear, [Goal], codes: [61000004]));

        Maple2.Server.Game.Trigger.TriggerContext.ReportClear(session, 61000006);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(test.TrophyCounter(OtherTrophy), Is.Null.Or.EqualTo(0));
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.Achieve }));

        // A player-opened mini-game field ends with the same action and is no code of these trophies.
        Maple2.Server.Game.Trigger.TriggerContext.ReportClear(session, 81000003);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(Sent(), Is.Empty);
    }

    [TestCase((byte) 1, ConditionType.play_rps_win)]
    [TestCase((byte) 2, ConditionType.play_rps_lose)]
    [TestCase((byte) 0, ConditionType.play_rps_draw)]
    public void RpsResult_CountsForTheTrophyThatNamesTheTicket(byte result, ConditionType type) {
        const int ticket = 20302424;
        ConditionType other = type == ConditionType.play_rps_win ? ConditionType.play_rps_lose : ConditionType.play_rps_win;
        GameSession session = Start(
            TestGameSession.Trophy(Trophy, type, [Goal], codes: [ticket]),
            TestGameSession.Trophy(OtherTrophy, other, [Goal], codes: [ticket]));

        MicrogameHandler.ReportResult(session, result, ticket);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(test.TrophyCounter(OtherTrophy), Is.Null.Or.EqualTo(0));
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.Achieve }));

        // The ticket of another event's game is no code of this trophy.
        MicrogameHandler.ReportResult(session, result, ticket + 1);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(Sent(), Is.Empty);
    }
    #endregion

    #region npc_assist_bonus, skill_die, auto_fishing
    [Test]
    public void AssistBonus_CountsForTheTrophyOfItsBoss() {
        GameSession session = Start(
            TestGameSession.Trophy(Trophy, ConditionType.npc_assist_bonus, [Goal], codes: [23000013]),
            TestGameSession.Trophy(OtherTrophy, ConditionType.npc_assist_bonus, [Goal], codes: [23000018]));

        Maple2.Server.Game.Model.FieldNpc.ReportAssistBonus(session, 23000013);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(test.TrophyCounter(OtherTrophy), Is.Null.Or.EqualTo(0));
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.Achieve }));

        // A boss no trophy names counts for none.
        Maple2.Server.Game.Model.FieldNpc.ReportAssistBonus(session, 29000142);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(Sent(), Is.Empty);
    }

    [Test]
    public void SkillDie_CountsForTheTrophyThatNamesTheSkill() {
        GameSession session = Start(
            TestGameSession.Trophy(Trophy, ConditionType.skill_die, [Goal], codes: [50100394, 50100405, 50100406]),
            TestGameSession.Trophy(OtherTrophy, ConditionType.skill_die, [Goal], codes: [70000500]));

        session.ConditionUpdate(ConditionType.skill_die, codeLong: 50100405);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(test.TrophyCounter(OtherTrophy), Is.Null.Or.EqualTo(0));
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.Achieve }));

        session.ConditionUpdate(ConditionType.skill_die, codeLong: 50100365);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(Sent(), Is.Empty);
    }

    [TestCase(500, 0, true)]
    [TestCase(500, 1, false)]
    [TestCase(0, 0, false)] // a second hit in the tick of the death
    public void KilledByHit_OnlyTheHitThatTakesTheLastHealth(long before, long after, bool expected) {
        Assert.That(Maple2.Server.Game.Model.FieldPlayer.KilledByHit(before, after), Is.EqualTo(expected));
    }

    [Test]
    public void AutoCatch_CountsForTheAutoFishingTrophy() {
        GameSession session = Start(TestGameSession.Trophy(Trophy, ConditionType.auto_fishing, [Goal]));

        Maple2.Server.Game.Manager.FishingManager.ReportAutoCatch(session, hasAutoFish: false);
        Assert.That(test.TrophyCounter(Trophy), Is.Null.Or.EqualTo(0));
        Assert.That(Sent(), Is.Empty);

        Maple2.Server.Game.Manager.FishingManager.ReportAutoCatch(session, hasAutoFish: true);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.Achieve }));
    }
    #endregion

    #region quest conditions: jump, fish
    private static QuestMetadata QuestWith(int id, ConditionType type, int[]? codes = null, int[]? targets = null) {
        var condition = new ConditionMetadata(type, 50,
            codes == null ? null : new ConditionMetadata.Parameters(Integers: codes),
            targets == null ? null : new ConditionMetadata.Parameters(Integers: targets));
        return TestGameSession.QuestData(id) with { Conditions = [condition] };
    }

    private static QuestMetadata QuestWith(int id, ConditionMetadata condition) =>
        TestGameSession.QuestData(id) with { Conditions = [condition] };

    private static Maple2.PacketLib.Tools.ByteReader Jump() => TestGameSession.Packet(writer => {
        writer.WriteByte(0); // Jump
        writer.WriteByte(0);
        writer.WriteInt(0);
        writer.WriteBytes(new byte[12]); // position
    });

    [Test]
    public void Jump_CountsForTheQuestOfItsMapOnly() {
        GameSession session = Start();
        Quest anywhere = test.StartQuest(QuestWith(QuestId, ConditionType.jump));
        Quest here = test.StartQuest(QuestWith(QuestId + 1, ConditionType.jump, codes: [Town]));
        Quest elsewhere = test.StartQuest(QuestWith(QuestId + 2, ConditionType.jump, codes: [Town + 1]));
        test.EnterMap(TestGameSession.Map(Town));

        new StateHandler().Handle(session, Jump());
        Assert.That(anywhere.Conditions[0].Counter, Is.EqualTo(1));
        Assert.That(here.Conditions[0].Counter, Is.EqualTo(1));
        Assert.That(elsewhere.Conditions[0].Counter, Is.Zero);
    }

    [TestCase(ConditionType.fish)]
    [TestCase(ConditionType.fish_big)]
    public void Fish_CountsForTheQuestOfItsMapOnly(ConditionType type) {
        const int fish = 10000001;
        GameSession session = Start();
        Quest anywhere = test.StartQuest(QuestWith(QuestId, type));
        Quest here = test.StartQuest(QuestWith(QuestId + 1, type, targets: [Town + 1]));
        // A map with a lower id than the map of the catch: it counted while the target was read as a minimum.
        Quest lower = test.StartQuest(QuestWith(QuestId + 2, type, targets: [Town]));
        Quest higher = test.StartQuest(QuestWith(QuestId + 3, type, targets: [Town + 2]));
        test.EnterMap(TestGameSession.Map(Town + 1));

        // As FishingManager.AddFish reports a catch.
        session.ConditionUpdate(type, codeLong: fish, targetLong: session.Field!.MapId);
        Assert.That(anywhere.Conditions[0].Counter, Is.EqualTo(1));
        Assert.That(here.Conditions[0].Counter, Is.EqualTo(1));
        Assert.That(lower.Conditions[0].Counter, Is.Zero);
        Assert.That(higher.Conditions[0].Counter, Is.Zero);
    }

    [Test]
    public void StayCube_CountsASecondOnTheMaterialOfTheQuest() {
        GameSession session = Start();
        Quest grass = test.StartQuest(QuestWith(QuestId, new ConditionMetadata(ConditionType.stay_cube, 60, null,
            new ConditionMetadata.Parameters(Strings: ["grass"]))));
        Quest snow = test.StartQuest(QuestWith(QuestId + 1, new ConditionMetadata(ConditionType.stay_cube, 60, null,
            new ConditionMetadata.Parameters(Strings: ["snow"]))));
        Quest here = test.StartQuest(QuestWith(QuestId + 2, ConditionType.stay_cube, codes: [Town]));
        Quest elsewhere = test.StartQuest(QuestWith(QuestId + 3, ConditionType.stay_cube, codes: [Town + 1]));
        test.EnterMap(TestGameSession.Map(Town));
        var id = new Maple2.Model.Metadata.FieldEntity.FieldEntityId(0, 0, string.Empty);
        var cube = new Maple2.Model.Metadata.FieldEntity.FieldBoxColliderEntity(id, default, default, 1f, default, default, false, false, MapAttribute.grass, 9);

        // Standing still: the block under the player is looked up once per second, whatever the state.
        Maple2.Server.Game.Model.FieldPlayer.ReportStayCube(session, cube);
        Maple2.Server.Game.Model.FieldPlayer.ReportStayCube(session, cube);
        Assert.That(grass.Conditions[0].Counter, Is.EqualTo(2));
        Assert.That(snow.Conditions[0].Counter, Is.Zero);
        Assert.That(here.Conditions[0].Counter, Is.EqualTo(2));
        Assert.That(elsewhere.Conditions[0].Counter, Is.Zero);

        // No cube (in the air) and a fluid count nothing.
        Maple2.Server.Game.Model.FieldPlayer.ReportStayCube(session, null);
        Maple2.Server.Game.Model.FieldPlayer.ReportStayCube(session, cube with { IsFluid = true });
        Assert.That(grass.Conditions[0].Counter, Is.EqualTo(2));
    }

    // survive_cube: one second alive in a liquid of the player's cell or the cell under it (trophy 22210016: 60 in lava).
    [Test]
    public void SurviveCube_CountsASecondAliveInTheLiquidOfTheCondition() {
        GameSession session = Start();
        Quest lava = test.StartQuest(QuestWith(QuestId, new ConditionMetadata(ConditionType.survive_cube, 60, null,
            new ConditionMetadata.Parameters(Strings: ["lava"]))));
        Quest here = test.StartQuest(QuestWith(QuestId + 1, ConditionType.survive_cube, codes: [Town]));
        Quest elsewhere = test.StartQuest(QuestWith(QuestId + 2, ConditionType.survive_cube, codes: [Town + 1]));
        Quest stay = test.StartQuest(QuestWith(QuestId + 3, ConditionType.stay_cube));
        test.EnterMap(TestGameSession.Map(Town));

        // Lava in both cells is one second.
        Maple2.Server.Game.Model.FieldPlayer.ReportSurviveCube(session, false, [LiquidType.lava, LiquidType.lava]);
        Maple2.Server.Game.Model.FieldPlayer.ReportSurviveCube(session, false, [LiquidType.lava]);
        Assert.That(lava.Conditions[0].Counter, Is.EqualTo(2));
        Assert.That(here.Conditions[0].Counter, Is.EqualTo(2));
        Assert.That(elsewhere.Conditions[0].Counter, Is.Zero);

        // Dead in lava adds nothing and keeps the sum; water is not lava; no liquid counts nothing.
        Maple2.Server.Game.Model.FieldPlayer.ReportSurviveCube(session, true, [LiquidType.lava]);
        Maple2.Server.Game.Model.FieldPlayer.ReportSurviveCube(session, false, [LiquidType.water]);
        Maple2.Server.Game.Model.FieldPlayer.ReportSurviveCube(session, false, []);
        Assert.That(lava.Conditions[0].Counter, Is.EqualTo(2));
        Assert.That(here.Conditions[0].Counter, Is.EqualTo(3));
        Assert.That(stay.Conditions[0].Counter, Is.Zero);
    }

    [Test]
    public void InstrumentTime_CountsForTheCategoryOfTheInstrument() {
        GameSession session = Start();
        Quest piano = test.StartQuest(QuestWith(QuestId, new ConditionMetadata(ConditionType.music_play_instrument_time, 20,
            new ConditionMetadata.Parameters(Integers: [1]), new ConditionMetadata.Parameters(Integers: [Town]))));
        Quest any = test.StartQuest(QuestWith(QuestId + 1, ConditionType.music_play_instrument_time));
        test.EnterMap(TestGameSession.Map(Town));

        // Instrument 2 is of category 2: 3 seconds for the quest of any instrument only.
        InstrumentHandler.ReportPlayTime(session, new InstrumentMetadata(2, 0, 1, 2, 0, 0), 3500);
        Assert.That(piano.Conditions[0].Counter, Is.Zero);
        Assert.That(any.Conditions[0].Counter, Is.EqualTo(3));

        // Instrument 6 is of category 1.
        InstrumentHandler.ReportPlayTime(session, new InstrumentMetadata(6, 0, 3, 1, 0, 0), 5000);
        Assert.That(piano.Conditions[0].Counter, Is.EqualTo(5));
        Assert.That(any.Conditions[0].Counter, Is.EqualTo(8));
    }
    #endregion

    #region guild notice
    [Test]
    public void GradeEarned_IsToldToTheGuildWithTheLastGradeMarked() {
        GameSession session = Start(TestGameSession.Trophy(Trophy, ConditionType.jump, [1, 2]));
        session.Player.Value.Character.GuildId = 77;

        session.ConditionUpdate(ConditionType.jump);
        session.ConditionUpdate(ConditionType.jump);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(test.World.GuildRequests.Select(request => request.RequestorId), Is.All.EqualTo(session.CharacterId));
        Assert.That(test.World.GuildRequests.Select(request => (request.TrophyNotice.GuildId, request.TrophyNotice.TrophyId,
            request.TrophyNotice.Grade, request.TrophyNotice.LastGrade)), Is.EqualTo(new[] {
            (77L, Trophy, 1, false),
            (77L, Trophy, 2, true),
        }));
    }

    [Test]
    public void GradeEarned_WithoutAGuildTellsNobody() {
        GameSession session = Start(TestGameSession.Trophy(Trophy, ConditionType.jump, [1]));

        session.ConditionUpdate(ConditionType.jump);

        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(test.World.GuildRequests, Is.Empty);
    }

    [Test]
    public void GuildNotice_KindIs3ForTheLastGradeAnd2Before() {
        byte[] progress = Maple2.Server.Game.Packets.GuildPacket.Achievement("a", Trophy, 1, false).ToArray();
        byte[] complete = Maple2.Server.Game.Packets.GuildPacket.Achievement("a", Trophy, 2, true).ToArray();
        // op, mode 35, name (length 1), trophy id, grade, kind
        Assert.That(progress.Length, Is.EqualTo(2 + 1 + 4 + 4 + 4 + 2));
        Assert.That(progress[2], Is.EqualTo(35));
        Assert.That(BitConverter.ToInt32(progress, 7), Is.EqualTo(Trophy));
        Assert.That(BitConverter.ToInt32(progress, 11), Is.EqualTo(1));
        Assert.That(BitConverter.ToInt16(progress, 15), Is.EqualTo(2));
        Assert.That(BitConverter.ToInt32(complete, 11), Is.EqualTo(2));
        Assert.That(BitConverter.ToInt16(complete, 15), Is.EqualTo(3));
    }
    #endregion

    #region claim
    // The claim of a title grade is answered with the title and the trophy; a claim with nothing due gets no answer.
    [Test]
    public void Claim_AnswersOnlyWhenARewardIsDue() {
        AchievementMetadata trophy = TestGameSession.Trophy(Trophy, ConditionType.use_merat, [10, Goal]);
        var grades = new Dictionary<int, AchievementMetadataGrade>(trophy.Grades);
        grades[1] = grades[1] with { Reward = new AchievementMetadataReward(AchievementRewardType.title, 10000001, 1, 1) };
        GameSession session = Start(trophy with { Grades = grades });
        session.Currency.Meret = 100;
        session.Currency.Meret -= 10;
        test.TakeSent();

        session.Achievement.ClaimReward(Trophy);
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.UserEnv, SendOp.Achieve }));
        Assert.That(session.Player.Value.Unlock.HasTitle(10000001), Is.True);

        session.Achievement.ClaimReward(Trophy);
        Assert.That(Sent(), Is.Empty);
    }

    // A dead player's claim (Achieve 3) is not taken: the trophy window sends none (uiachievedialog.cpp:249).
    [TestCase(true, false)]
    [TestCase(false, true)]
    public void Claim_NotTakenWhileDead(bool dead, bool given) {
        AchievementMetadata trophy = TestGameSession.Trophy(Trophy, ConditionType.use_merat, [10, Goal]);
        var grades = new Dictionary<int, AchievementMetadataGrade>(trophy.Grades);
        grades[1] = grades[1] with { Reward = new AchievementMetadataReward(AchievementRewardType.title, 10000001, 1, 1) };
        GameSession session = Start(trophy with { Grades = grades });
        session.Currency.Meret = 100;
        session.Currency.Meret -= 10;
        // The flag alone is what the handler reads.
        typeof(Maple2.Server.Game.Model.FieldPlayer).GetField("isDead", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(session.Player, dead);

        new AchievementHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(3);
            writer.WriteInt(Trophy);
        }));

        Assert.That(session.Player.Value.Unlock.HasTitle(10000001), Is.EqualTo(given));
    }

    // A skill point reward goes to the tree its subJobLevel names (achievedata.cpp:938): 1 the awakening tree, as
    // KR 21100076 and 21230121 give theirs; without it, the first tree. Their rank is 1 either way.
    [TestCase(1, 0, 4)]
    [TestCase(0, 4, 0)]
    public void Claim_SkillPointsGoToTheSubJobLevelsTree(int subJobLevel, int first, int awakening) {
        AchievementMetadata trophy = TestGameSession.Trophy(Trophy, ConditionType.use_merat, [10, Goal]);
        var grades = new Dictionary<int, AchievementMetadataGrade>(trophy.Grades);
        grades[1] = grades[1] with { Reward = new AchievementMetadataReward(AchievementRewardType.skillpoint, 0, 4, 1, subJobLevel) };
        GameSession session = Start(trophy with { Grades = grades });
        PacketHandlers.ProgressionOrderTests.LoadConfig(test, session);
        typeof(Maple2.Server.Game.Manager.ConfigManager).GetField("skillPoints", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(session.Config, new SkillPoint());
        int[] before = session.Config.ExtraSkillPoints();
        session.Currency.Meret = 100;
        session.Currency.Meret -= 10;

        session.Achievement.ClaimReward(Trophy);

        int[] after = session.Config.ExtraSkillPoints();
        Assert.That((after[0] - before[0], after[1] - before[1]), Is.EqualTo((first, awakening)));
    }

    // The claimed grade of an item reward is in the trophy's row before the item is given, so a crash between them
    // cannot give the item again after a relog; a refused store gives nothing and leaves the grade to claim.
    [Test]
    public void Claim_AnItemGradeIsStoredBeforeTheItem() {
        const int RewardItem = 20000001;
        test.Register(TestGameSession.Metadata(RewardItem));
        AchievementMetadata trophy = TestGameSession.Trophy(Trophy, ConditionType.use_merat, [10, Goal]);
        var grades = new Dictionary<int, AchievementMetadataGrade>(trophy.Grades);
        grades[1] = grades[1] with { Reward = new AchievementMetadataReward(AchievementRewardType.item, RewardItem, 3, 1) };
        GameSession session = Start(trophy with { Grades = grades });
        LoadConfig(session);
        session.Currency.Meret = 100;
        session.Currency.Meret -= 10;
        test.TakeSent();
        int Held() => session.Item.Inventory.Find(RewardItem).Sum(item => item.Amount);
        int StoredGrade() {
            using Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context();
            return db.GetAchievements(test.CharacterId)[Trophy].RewardGrade;
        }

        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Achievement>()
            .Any(entry => entry.State == Microsoft.EntityFrameworkCore.EntityState.Modified);
        session.Achievement.ClaimReward(Trophy);
        test.FailSave = null;
        Assert.Multiple(() => {
            Assert.That(test.TakeSentOps(), Is.Empty);
            Assert.That(Held(), Is.EqualTo(0));
            Assert.That(StoredGrade(), Is.EqualTo(1));
        });
        test.Errors.Clear();

        session.Achievement.ClaimReward(Trophy);
        Assert.That(Held(), Is.EqualTo(3));
        Assert.That(StoredGrade(), Is.EqualTo(2));
        session.Achievement.ClaimReward(Trophy);
        Assert.That(Held(), Is.EqualTo(3));
    }

    // A stat point grade given at its completion (kept in memory) and then an item grade claimed: the claim's stored
    // row is past the stat point grade, so the point is stored with it, as a crash then would lose it for good.
    [Test]
    public void Claim_AnItemGradeStoresTheStatPointsOfTheGradesBefore() {
        const int RewardItem = 20000001;
        test.Register(TestGameSession.Metadata(RewardItem));
        AchievementMetadata trophy = TestGameSession.Trophy(Trophy, ConditionType.use_merat, [10, Goal]);
        var grades = new Dictionary<int, AchievementMetadataGrade>(trophy.Grades);
        grades[1] = grades[1] with { Reward = new AchievementMetadataReward(AchievementRewardType.statpoint, 0, 2, 1) };
        grades[2] = grades[2] with { Reward = new AchievementMetadataReward(AchievementRewardType.item, RewardItem, 1, 1) };
        GameSession session = Start(trophy with { Grades = grades });
        LoadConfig(session);
        session.Currency.Meret = 2 * Goal;
        session.Currency.Meret -= Goal;
        Assert.That(session.Config.StatPoints(AttributePointSource.Trophy), Is.EqualTo(2));

        session.Achievement.ClaimReward(Trophy);
        using Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context();
        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Find(RewardItem).Sum(item => item.Amount), Is.EqualTo(1));
            Assert.That(db.GetAchievements(test.CharacterId)[Trophy].RewardGrade, Is.EqualTo(3));
            Assert.That(db.LoadCharacterConfig(test.CharacterId).Item10?[AttributePointSource.Trophy], Is.EqualTo(2));
        });
    }
    #endregion

    #region fame_grade
    // A fame grade trophy: code the alliances, target the grade, one count to complete (as 22500019 and 22500001).
    private static AchievementMetadata FameTrophy(int id, int grade, params int[] alliances) {
        var condition = new ConditionMetadata(ConditionType.fame_grade, 1,
            new ConditionMetadata.Parameters(Integers: alliances), new ConditionMetadata.Parameters(Integers: [grade]));
        return new AchievementMetadata(id, $"{id}", false, AchievementCategory.Life, [],
            new Dictionary<int, AchievementMetadataGrade> { [1] = new AchievementMetadataGrade(1, condition, null) });
    }

    private GameSession StartWithFame(params AchievementMetadata[] trophies) {
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType>(), GradeRows: [
            new FameTable.Grade(AllianceType.GreenHoods, 1, 0),
            new FameTable.Grade(AllianceType.GreenHoods, 2, 10000),
            new FameTable.Grade(AllianceType.GreenHoods, 3, 30000),
            new FameTable.Grade(AllianceType.DarkWind, 1, 0),
            new FameTable.Grade(AllianceType.DarkWind, 2, 10000),
        ]));
        return Start(trophies);
    }

    private int Achieves() => Sent().Count(op => op == SendOp.Achieve);

    [Test]
    public void FameGrade_AGainPassingTwoGradesCountsBoth() {
        GameSession session = StartWithFame(FameTrophy(Trophy, 2, (int) AllianceType.GreenHoods),
            FameTrophy(OtherTrophy, 3, (int) AllianceType.GreenHoods));

        session.Quest.AddFamePoints(AllianceType.GreenHoods, 9999);
        Assert.That(test.TrophyCounter(Trophy), Is.Null);
        Assert.That(Achieves(), Is.EqualTo(0));

        session.Quest.AddFamePoints(AllianceType.GreenHoods, 20001);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(test.TrophyCounter(OtherTrophy), Is.EqualTo(1));
        Assert.That(Achieves(), Is.EqualTo(2));
    }

    // The Sky Fortress trophies take any of the five alliances; another alliance's grade does not count.
    [Test]
    public void FameGrade_AnyAllianceCodeAndOtherAlliance() {
        GameSession session = StartWithFame(FameTrophy(Trophy, 2, 1, 2, 3, 4, 5),
            FameTrophy(OtherTrophy, 2, (int) AllianceType.GreenHoods));

        session.Quest.AddFamePoints(AllianceType.DarkWind, 10000);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(test.TrophyCounter(OtherTrophy), Is.Null);
        Assert.That(Achieves(), Is.EqualTo(1));
    }

    // A grade already counted moves nothing: a later gain sends no trophy update again.
    [Test]
    public void FameGrade_RepeatGainSendsNothing() {
        GameSession session = StartWithFame(FameTrophy(Trophy, 2, (int) AllianceType.GreenHoods));

        session.Quest.AddFamePoints(AllianceType.GreenHoods, 10000);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(Achieves(), Is.EqualTo(1));

        session.Quest.AddFamePoints(AllianceType.GreenHoods, 500);
        session.Quest.AddFamePoints(AllianceType.GreenHoods, 25000);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(Achieves(), Is.EqualTo(0));
    }
    #endregion

    #region quest_alliance_by_grade
    // A mission rank trophy: code the rank letter, target the alliances, one count to complete (as 22500034 "complete
    // D Rank missions", code D, target 1 to 5).
    private static AchievementMetadata RankTrophy(int id, string letter, params int[] alliances) {
        var condition = new ConditionMetadata(ConditionType.quest_alliance_by_grade, 1,
            new ConditionMetadata.Parameters(Strings: [letter]), new ConditionMetadata.Parameters(Integers: alliances));
        return new AchievementMetadata(id, $"{id}", false, AchievementCategory.Life, [],
            new Dictionary<int, AchievementMetadataGrade> { [1] = new AchievementMetadataGrade(1, condition, null) });
    }

    private Quest StartMission(int id, AllianceType alliance, int rank) {
        QuestMetadata data = TestGameSession.QuestData(id, QuestType.AllianceQuest);
        return test.StartQuest(data with { Basic = data.Basic with { Alliance = alliance, Rank = rank } });
    }

    private GameSession StartWithMissions(params AchievementMetadata[] trophies) {
        test.SetTable(new ChangeJobTable(new Dictionary<Job, ChangeJobMetadata>()));
        test.SetTable(new ChapterBookTable(new Dictionary<int, ChapterBookTable.Entry>()));
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType>()));
        return Start(trophies);
    }

    // A D-rank Green Hoods mission counts for the D trophy only: a higher rank does not count the lower trophies, as
    // each reads "complete N <letter> Rank missions".
    [Test]
    public void QuestAllianceByGrade_CountsTheMissionsRankOnly() {
        GameSession session = StartWithMissions(RankTrophy(Trophy, "D", 1, 2, 3, 4, 5), RankTrophy(OtherTrophy, "C", 1, 2, 3, 4, 5));
        Quest d = StartMission(QuestId, AllianceType.GreenHoods, 4);
        Quest s = StartMission(QuestId + 1, AllianceType.GreenHoods, 0);

        Assert.That(session.Quest.Complete(s), Is.True);
        Assert.That(test.TrophyCounter(Trophy), Is.Null);
        Assert.That(test.TrophyCounter(OtherTrophy), Is.Null);
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.Quest }));

        Assert.That(session.Quest.Complete(d), Is.True);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
        Assert.That(test.TrophyCounter(OtherTrophy), Is.Null);
        Assert.That(Sent(), Is.EqualTo(new[] { SendOp.Quest, SendOp.Achieve }));
    }

    // The Georg trophies (22501045 to 22501047) take alliance 9 only; a Sky Fortress mission of the same rank does not
    // count for them.
    [Test]
    public void QuestAllianceByGrade_OtherAllianceDoesNotCount() {
        GameSession session = StartWithMissions(RankTrophy(Trophy, "B", 9));
        Quest skyFortress = StartMission(QuestId, AllianceType.DarkWind, 2);
        Quest georg = StartMission(QuestId + 1, (AllianceType) 9, 2);

        Assert.That(session.Quest.Complete(skyFortress), Is.True);
        Assert.That(test.TrophyCounter(Trophy), Is.Null);

        Assert.That(session.Quest.Complete(georg), Is.True);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(1));
    }
    #endregion

    #region subjob_change
    private const int AdvanceQuestId = 20002333;
    private const int AllClassesTrophy = 90100000;
    private const int KnightTrophy = 90100001;
    private const int BerserkerTrophy = 90100002;

    // A Knight whose job advancement quest (changejob.xml: Knight to Knight II, end quest 20002333) is started.
    private GameSession StartAdvancingKnight() {
        test.SetTable(new ChangeJobTable(new Dictionary<Job, ChangeJobMetadata> {
            [Job.Knight] = new(Job.Knight, Job.KnightII, 0, AdvanceQuestId),
        }));
        test.SetTable(new ChapterBookTable(new Dictionary<int, ChapterBookTable.Entry>()));
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType>()));
        // 90100000 "Change jobs" takes any class's advanced job, 90100001 Knight II only, 90100002 Berserker II only.
        GameSession session = Start(
            TestGameSession.Trophy(AllClassesTrophy, ConditionType.subjob_change, [1],
                codes: [101, 201, 301, 401, 501, 601, 701, 801, 901, 1001, 1101]),
            TestGameSession.Trophy(KnightTrophy, ConditionType.subjob_change, [1], codes: [101]),
            TestGameSession.Trophy(BerserkerTrophy, ConditionType.subjob_change, [1], codes: [201]));
        PacketHandlers.ProgressionOrderTests.LoadConfig(test, session);
        session.Player.Value.Character.Job = Job.Knight;
        return session;
    }

    [Test]
    public void SubjobChange_TheAdvancementCountsItsClassAndTheAnyClassTrophy() {
        GameSession session = StartAdvancingKnight();
        Quest other = test.StartQuest(TestGameSession.QuestData(AdvanceQuestId + 1));
        Quest advance = test.StartQuest(TestGameSession.QuestData(AdvanceQuestId));

        // Another quest does not advance the job, so nothing counts.
        Assert.That(session.Quest.Complete(other), Is.True);
        Assert.That(session.Player.Value.Character.Job, Is.EqualTo(Job.Knight));
        Assert.That(test.TrophyCounter(KnightTrophy), Is.Null);
        Assert.That(test.TrophyCounter(AllClassesTrophy), Is.Null);
        test.TakeSent();

        Assert.That(session.Quest.Complete(advance), Is.True);
        Assert.That(session.Player.Value.Character.Job, Is.EqualTo(Job.KnightII));
        Assert.That(test.TrophyCounter(KnightTrophy), Is.EqualTo(1));
        Assert.That(test.TrophyCounter(AllClassesTrophy), Is.EqualTo(1));
        Assert.That(test.TrophyCounter(BerserkerTrophy), Is.Null);
        Assert.That(Sent().Count(op => op == SendOp.Achieve), Is.EqualTo(2));
    }
    #endregion

    #region remake records
    // "Change the bonus attributes on a single item {0} time(s)": each change reports the item's change count, so a
    // second item's lower count leaves the trophy at the first item's.
    [TestCase(ConditionType.item_remake_option_record)]
    [TestCase(ConditionType.pet_remake_option_record)]
    public void RemakeRecord_KeepsTheMostChangedItem(ConditionType type) {
        GameSession session = Start(TestGameSession.Trophy(Trophy, type, [Goal]));

        session.ConditionUpdate(type, counter: 1);
        session.ConditionUpdate(type, counter: 2);
        session.ConditionUpdate(type, counter: 3);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(3));
        Assert.That(Achieves(), Is.EqualTo(3));

        session.ConditionUpdate(type, counter: 1); // another item's first change
        session.ConditionUpdate(type, counter: 3);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(3));
        Assert.That(Achieves(), Is.EqualTo(0));
        session.ConditionUpdate(type, counter: 4);
        Assert.That(test.TrophyCounter(Trophy), Is.EqualTo(4));
    }
    #endregion
    // The grade's item cannot be written: the grade stays to claim, stored too, and the next claim gives it once.
    // Before, the grade was stored as claimed first and the item was lost.
    [Test]
    public void Claim_TheItemIsNotStored_TheGradeStays() {
        const int RewardItem = 20000001;
        test.Register(TestGameSession.Metadata(RewardItem));
        AchievementMetadata trophy = TestGameSession.Trophy(Trophy, ConditionType.use_merat, [10, Goal]);
        var grades = new Dictionary<int, AchievementMetadataGrade>(trophy.Grades);
        grades[1] = grades[1] with { Reward = new AchievementMetadataReward(AchievementRewardType.item, RewardItem, 3, 1) };
        GameSession session = Start(trophy with { Grades = grades });
        LoadConfig(session);
        session.Currency.Meret = 100;
        session.Currency.Meret -= 10;
        int Held() => session.Item.Inventory.Find(RewardItem).Sum(item => item.Amount);
        int Grade() => session.Achievement.TryGetAchievement(Trophy, out Achievement? achievement) ? achievement.RewardGrade : 0;
        test.FailSave = TestGameSession.NewItem(RewardItem);

        session.Achievement.ClaimReward(Trophy);
        test.FailSave = null;

        Assert.That((Held(), Grade()), Is.EqualTo((0, 1)));

        session.Achievement.ClaimReward(Trophy);
        session.Achievement.ClaimReward(Trophy);

        using Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context();
        Assert.That((Held(), Grade(), db.GetAchievements(test.CharacterId)[Trophy].RewardGrade), Is.EqualTo((3, 2, 2)));
    }
}
