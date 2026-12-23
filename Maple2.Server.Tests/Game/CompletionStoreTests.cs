using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game.PacketHandlers;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// A quest's exp, fame and job change are stored with its completion (QuestManager.Complete), and what the memory alone
// held after it (trophies, started quests, levels) is made up at the next login (QuestManager.CatchUpProgress). A crash
// is the database as it is at one moment: what a test reads there is what the next login loads. The ids are made up.
public partial class CompletionStoreTests {
    protected const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    protected const int QuestId = 80000021;
    private const int Other = 80000022, Counting = 80000023;
    protected const int AwakeningTrophy = 90100000, ClearTrophy = 22000901, ManyTrophy = 22000902;
    protected const AllianceType Alliance = AllianceType.MapleAlliance;

    // The session under test; the MySQL subclass gives one on a real database.
    protected virtual TestGameSession NewSession() => new();

    protected TestGameSession test = null!;
    protected GameSession session => test.Session;
    protected Quest quest = null!;
    protected int fame;
    // What the database holds before the login.
    private Action? beforeStart;

    [TearDown]
    public void TearDown() {
        beforeStart = null;
        if (test != null) {
            test.FailSave = null;
        }
    }

    private static QuestMetadata Data(int id, int repeat = 0, int account = 0, int chapter = 0, params ConditionMetadata[] conditions) {
        QuestMetadata metadata = TestGameSession.QuestData(id);
        return metadata with {
            Basic = metadata.Basic with { Repeat = repeat, Account = account, ChapterId = chapter },
            Conditions = conditions,
        };
    }

    // A session with the tables a completion, a level and an awakening (Newbie to Knight by QuestId) read. Level 1 takes
    // 1000 exp. No quest yet.
    protected void Login(params AchievementMetadata[] trophies) {
        test = NewSession();
        test.SetTable(new ChapterBookTable(new Dictionary<int, ChapterBookTable.Entry>()));
        test.SetTable(new ChangeJobTable(new Dictionary<Job, ChangeJobMetadata> { [Job.Newbie] = new(Job.Newbie, Job.Knight, 0, QuestId) }));
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType>()));
        test.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>>(), new Dictionary<int, long> {
            [1] = 1000, [2] = 100000, [3] = 100000,
        }));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { characterMaxLevel = 70, UserRevivalPaneltyMinLevel = 10 });
        test.SetTable(new PrestigeLevelRewardTable(new Dictionary<int, PrestigeLevelRewardMetadata>()));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        test.AddAchievement(trophies);
        beforeStart?.Invoke();
        test.Start();
        ProgressionOrderTests.LoadConfig(test, session);
        typeof(ConfigManager).GetField("skillPoints", Any)!.SetValue(session.Config, new SkillPoint());
    }

    protected static AchievementMetadata Awakening() =>
        TestGameSession.Trophy(AwakeningTrophy, ConditionType.subjob_change, [1], [(int) Job.Knight]);

    // QuestId in progress: 500 mesos, 400 exp, fame of an alliance and the awakening.
    protected void HoldQuest(int exp = 400) {
        QuestMetadata metadata = Data(QuestId);
        metadata = metadata with {
            Basic = metadata.Basic with { Alliance = Alliance, Rank = 3 },
            CompleteReward = metadata.CompleteReward with { Meso = 500, Exp = exp, UseMainFamePoint = 1 },
        };
        fame = AllianceMissions.FameReward(metadata);
        Assert.That(fame, Is.GreaterThan(0));
        test.Register(metadata);
        quest = test.StartQuest(metadata);
        quest.StartTime = 100;
        test.TakeSent();
    }

    // A quest the character completed.
    private Quest Completed(QuestMetadata metadata, long start = 100, long end = 200) {
        test.Register(metadata);
        Quest done = test.StartQuest(metadata);
        done.State = QuestState.Completed;
        done.StartTime = start;
        done.EndTime = end;
        done.CompletionCount = 1;
        return done;
    }

    protected record struct Progress(QuestState Quest, long Meso, long Exp, short Level, int Fame, Job Job);

    // What the next login would load now.
    protected Progress Stored() {
        using var context = new Ms2Context(test.Options);
        Maple2.Database.Model.Character character = context.Character.AsNoTracking().Single(row => row.Id == test.CharacterId);
        Maple2.Database.Model.CharacterUnlock unlock = context.CharacterUnlock.AsNoTracking().Single(row => row.CharacterId == test.CharacterId);
        QuestState state = context.Quest.AsNoTracking().Single(row => row.OwnerId == test.CharacterId && row.Id == QuestId).State;
        return new Progress(state, test.StoredMeso(), character.Experience.Exp, character.Level,
            unlock.FamePoints?.TryGetValue(Alliance, out int points) == true ? points : 0, character.Job);
    }

    protected Progress InMemory() {
        Player player = session.Player.Value;
        return new Progress(quest.State, session.Currency.Meso, player.Character.Exp, player.Character.Level,
            player.Unlock.FamePoints.TryGetValue(Alliance, out int points) ? points : 0, player.Character.Job);
    }

    protected Progress Open => new(QuestState.Started, 0, 0, 1, 0, Job.Newbie);
    protected Progress Paid => new(QuestState.Completed, 500, 400, 1, fame, Job.Knight);

    // A crash as soon as the completion is stored: the quest cannot be done again, and all it gave is there. Before,
    // the exp, the fame and the job came with the next session save.
    [Test]
    public void AQuest_IsStoredWithItsExpFameAndJob() {
        Login(Awakening());
        HoldQuest();
        Progress? crash = null;
        test.World.OnRelease = () => crash ??= Stored();

        Assert.That(session.Quest.Complete(quest), Is.True);

        Assert.Multiple(() => {
            Assert.That(crash, Is.EqualTo(Paid));
            Assert.That(InMemory(), Is.EqualTo(Paid), "given once in memory too");
            Assert.That(test.TrophyCounter(AwakeningTrophy), Is.EqualTo(1));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // What a quest done once counted is saved soon after it; a repeatable one waits for the timed save.
    [TestCase(0, true)]
    [TestCase(1, false)]
    public void AQuestDoneOnce_AsksForASave(int repeat, bool saves) {
        Login();
        QuestMetadata metadata = Data(Other, repeat);
        test.Register(metadata);
        Quest held = test.StartQuest(metadata);

        Assert.That(session.Quest.Complete(held), Is.True);

        Assert.That(typeof(GameSession).GetField("saveSoonField", Any)!.GetValue(session), saves ? Is.Not.Null : Is.Null);
    }

    // The gain goes on top of the stored character: exp of a kill since the last save is not written with it, and is not
    // lost from memory either.
    [Test]
    public void AQuest_StoresItsOwnGainAlone() {
        Login(Awakening());
        HoldQuest();
        session.Player.Value.Character.Exp = 90;

        session.Quest.Complete(quest);

        Assert.That((Stored().Exp, InMemory().Exp), Is.EqualTo((400L, 490L)));
    }

    // Rows made before fame was stored hold no points at all.
    [Test]
    public void AQuest_OfACharacterWithoutFamePoints_StoresThem() {
        Login(Awakening());
        HoldQuest();
        using (var context = new Ms2Context(test.Options)) {
            context.CharacterUnlock.AsTracking().Single(row => row.CharacterId == test.CharacterId).FamePoints = null!;
            context.SaveChanges();
        }

        Assert.That(session.Quest.Complete(quest), Is.True);

        Assert.That(Stored().Fame, Is.EqualTo(fame));
    }

    // A store refused at the character's row pays nothing; done again, it pays once.
    [Test]
    public void AQuestNotStored_GivesNothing_ThenOnce() {
        Login(Awakening());
        HoldQuest();
        Progress? atRelease = null;
        test.World.OnRelease = () => atRelease ??= InMemory();
        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Character>()
            .Any(entry => entry.State == EntityState.Modified && entry.Entity.Job == Job.Knight);

        Assert.That(session.Quest.Complete(quest), Is.False);
        test.FailSave = null;
        Assert.That((atRelease, InMemory()), Is.EqualTo(((Progress?) Open, Open)));

        Assert.That(session.Quest.Complete(quest), Is.True);
        Assert.That((Stored(), InMemory()), Is.EqualTo((Paid, Paid)));
    }
}
