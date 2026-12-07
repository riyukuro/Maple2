using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Server.Core.Constants;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.Manager;

// require progressQuest, unrequire and guildNpcLevel (CQuestManagerCommon::CanAcceptQuest, questdata.cpp:501-517
// and 569) and dayOfWeek (vfunc_o10_21, questdata.cpp:342): CanStart refuses a quest the client would not accept.
// They gate accepting only: a held quest stays held when its require stops holding.
public class QuestRequireTests {
    private const int Other = 10001003;
    private const int Main = 10001004;
    private const int GuildQuest = 73000001;

    private TestGameSession test = null!;
    private GameSession session = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
        session = test.Session;
        test.Register(TestGameSession.QuestData(Other));
    }

    private QuestMetadata Register(QuestMetadataRequire require, int id = Main) {
        QuestMetadata quest = TestGameSession.QuestData(id);
        quest = quest with { Require = require };
        test.Register(quest);
        return quest;
    }

    private static QuestMetadataRequire Require() => TestGameSession.QuestData(Main).Require;

    private void Hold(QuestState state) {
        session.QuestMetadata.TryGet(Other, out QuestMetadata? metadata);
        test.StartQuest(metadata!).State = state;
    }

    // The player's guild with its quest npc at a level (0: no quest npc), or no guild (null).
    private void SetGuild(int? questNpcLevel) {
        Guild? guild = null;
        if (questNpcLevel != null) {
            guild = new Guild(39990001, "a", 1, 4000000001L, "a");
            if (questNpcLevel > 0) {
                guild.Npcs.Add(new GuildNpc(GuildNpcType.Quest, questNpcLevel.Value));
            }
        }
        var manager = (GuildManager) RuntimeHelpers.GetUninitializedObject(typeof(GuildManager));
        GC.SuppressFinalize(manager);
        typeof(GuildManager).GetField("<Guild>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(manager, guild);
        session.Guild = manager;
    }

    [TestCase(null, true)]
    [TestCase(QuestState.Started, false)]
    [TestCase(QuestState.Completed, false)]
    public void Unrequire(QuestState? held, bool canStart) {
        if (held != null) {
            Hold(held.Value);
        }
        Assert.That(session.Quest.CanStart(Register(Require() with { Unrequire = [Other] })), Is.EqualTo(canStart));
    }

    [TestCase(null, false)]
    [TestCase(QuestState.Started, true)]
    [TestCase(QuestState.Completed, false)]
    public void ProgressQuest(QuestState? held, bool canStart) {
        if (held != null) {
            Hold(held.Value);
        }
        Assert.That(session.Quest.CanStart(Register(Require() with { ProgressQuest = [Other] })), Is.EqualTo(canStart));
    }

    [TestCase(0, false, 0, true)]
    [TestCase(1, false, 0, false)] // no guild
    [TestCase(1, true, 0, false)]  // a guild without its quest npc
    [TestCase(1, true, 1, true)]
    [TestCase(1, true, 2, false)]  // exact: a level-2 guild takes only the level-2 groups
    [TestCase(2, true, 2, true)]
    public void MeetsGuildNpcLevel(int required, bool inGuild, int level, bool meets) {
        Assert.That(QuestRules.MeetsGuildNpcLevel(required, inGuild, level), Is.EqualTo(meets));
    }

    [TestCase(null, false)]
    [TestCase(0, false)]
    [TestCase(1, true)]
    [TestCase(2, false)]
    public void CanStart_GuildNpcLevel(int? questNpcLevel, bool canStart) {
        SetGuild(questNpcLevel);
        Assert.That(session.Quest.CanStart(Register(Require() with { GuildNpcLevel = 1 }, GuildQuest)), Is.EqualTo(canStart));
    }

    // require subJob (questdata.cpp:476; KR 40002788 lists the first-awakened jobs 101-1101): an unawakened job is
    // refused.
    [TestCase(Job.Knight, false)]
    [TestCase(Job.KnightII, true)]
    public void CanStart_SubJob(Job job, bool canStart) {
        session.Player.Value.Character.Job = job;
        Assert.That(session.Quest.CanStart(Register(Require() with { SubJob = [101, 201] })), Is.EqualTo(canStart));
    }

    // require guildLevel 0 (questdata.cpp:553; KR 90000720): a player in a guild is refused. No attribute (-1) takes any.
    [TestCase(null, 0, true)]
    [TestCase(0, 0, false)]
    [TestCase(0, -1, true)]
    public void CanStart_GuildLevel(int? questNpcLevel, int guildLevel, bool canStart) {
        SetGuild(questNpcLevel);
        Assert.That(session.Quest.CanStart(Register(Require() with { GuildLevel = guildLevel })), Is.EqualTo(canStart));
    }

    [TestCase(-1, false, 0, true)]
    [TestCase(1, false, 0, false)]
    [TestCase(2, true, 1, false)]
    [TestCase(2, true, 2, true)]
    [TestCase(2, true, 3, true)]
    public void MeetsGuildLevel(int required, bool inGuild, int level, bool meets) {
        Assert.That(QuestRules.MeetsGuildLevel(required, inGuild, level), Is.EqualTo(meets));
    }

    // The quest table's json (the db's options, which leave out default values) keeps a guildLevel of 0: read back
    // as the -1 default it would check nothing (quest 90000720).
    [TestCase(-1)]
    [TestCase(0)]
    [TestCase(3)]
    public void GuildLevel_KeptInTheStoredJson(int guildLevel) {
        var options = (System.Text.Json.JsonSerializerOptions) typeof(Maple2.Database.Extensions.PropertyBuilderExtensions)
            .GetField("Options", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        string json = System.Text.Json.JsonSerializer.Serialize(Require() with { GuildLevel = guildLevel }, options);

        Assert.That(System.Text.Json.JsonSerializer.Deserialize<QuestMetadataRequire>(json, options)!.GuildLevel, Is.EqualTo(guildLevel));
    }

    // require mentor and mentee (questdata.cpp:605; KR 70600056, 70600057): the player's registered mentoring role.
    [TestCase(MentorRole.None, false, false)]
    [TestCase(MentorRole.Mentor, true, false)]
    [TestCase(MentorRole.Mentee, false, true)]
    [TestCase(MentorRole.MentorCandidate, false, false)]
    [TestCase(MentorRole.UnregisteredMentee, false, false)]
    public void CanStart_MentorAndMentee(MentorRole role, bool mentorQuest, bool menteeQuest) {
        session.Player.Value.Character.MentorRole = role;
        Assert.Multiple(() => {
            Assert.That(session.Quest.CanStart(Register(Require() with { Mentor = true })), Is.EqualTo(mentorQuest));
            Assert.That(session.Quest.CanStart(Register(Require() with { Mentee = true }, Main + 1)), Is.EqualTo(menteeQuest));
        });
    }

    // require vip (questdata.cpp:609; KR 70700061): premium time must be left.
    [TestCase(-60, false)]
    [TestCase(3600, true)]
    public void CanStart_Vip(int premiumLeft, bool canStart) {
        session.Player.Value.Account.PremiumTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + premiumLeft;
        Assert.That(session.Quest.CanStart(Register(Require() with { Vip = true })), Is.EqualTo(canStart));
    }

    // require equipment (questdata.cpp:611; KR 95000000-95000008): one listed item must be worn.
    [TestCase(false, false)]
    [TestCase(true, true)]
    public void CanStart_Equipment(bool worn, bool canStart) {
        const int Listed = 11850151;
        if (worn) {
            session.Item.Equips.Outfit[EquipSlot.CL] = new Maple2.Model.Game.Item(TestGameSession.Metadata(Listed, EquipSlot.CL, Gender.All, type: 1)) {
                Uid = 998, Group = ItemGroup.Outfit, Slot = (short) EquipSlot.CL,
            };
        }
        Assert.That(session.Quest.CanStart(Register(Require() with { Equipment = [11850152, Listed] })), Is.EqualTo(canStart));
    }

    // 2026-11-12 is a Thursday (5); 2026-11-15 a Sunday (1), 2026-11-14 a Saturday (7).
    [TestCase(2026, 11, 12, null, true)]
    [TestCase(2026, 11, 12, new[] { 4 }, false)]
    [TestCase(2026, 11, 11, new[] { 4 }, true)]
    [TestCase(2026, 11, 15, new[] { 1, 6, 7 }, true)]
    [TestCase(2026, 11, 14, new[] { 1, 6, 7 }, true)]
    [TestCase(2026, 11, 13, new[] { 1, 6, 7 }, true)]
    [TestCase(2026, 11, 12, new[] { 1, 6, 7 }, false)]
    public void OnWeekday(int year, int month, int day, int[]? weekdays, bool on) {
        Assert.That(QuestRules.OnWeekday(weekdays, new DateTime(year, month, day, 23, 59, 0)), Is.EqualTo(on));
    }

    [Test]
    public void CanStart_Weekday() {
        int today = (int) DateTime.Now.DayOfWeek + 1;
        int otherDay = today % 7 + 1;
        Assert.Multiple(() => {
            Assert.That(session.Quest.CanStart(Register(Require() with { Weekdays = [today] })), Is.True);
            Assert.That(session.Quest.CanStart(Register(Require() with { Weekdays = [otherDay] }, Main + 1)), Is.False);
        });
    }

    // The login auto start reads the guild's quest npc level: EnterServer starts the auto start quests once the guild
    // manager is made (a guild quest read a null guild at login before).
    [TestCase(1, true)]
    [TestCase(2, false)]
    [TestCase(null, false)]
    public void StartAutoQuests_ReadsTheGuildNpcLevel(int? questNpcLevel, bool started) {
        SetGuild(questNpcLevel);
        // The first GetQuests loads the (empty) metadata db; the quests registered after it are in its list.
        _ = session.QuestMetadata.GetQuests();
        QuestMetadata metadata = TestGameSession.QuestData(GuildQuest);
        test.Register(metadata with {
            Basic = metadata.Basic with { AutoStart = true },
            Require = Require() with { GuildNpcLevel = 1 },
        });
        session.Quest.StartAutoQuests();
        Assert.That(session.Quest.TryGetQuest(GuildQuest, out Quest? quest) && quest.State == QuestState.Started, Is.EqualTo(started));
    }

    // An account-wide auto start quest is held and its start packet (Quest 2) sent like a character's one: the client
    // adds a quest only from Quest 2 or the login list (CQuestManager::OnQuest, questmanager_2.cpp:959-1022).
    [Test]
    public void StartAutoQuests_SendsTheAccountQuestStart() {
        _ = session.QuestMetadata.GetQuests();
        QuestMetadata metadata = TestGameSession.QuestData(GuildQuest);
        test.Register(metadata with { Basic = metadata.Basic with { AutoStart = true, Account = 1 } });
        test.TakeSent();
        session.Quest.StartAutoQuests();
        List<byte[]> sent = test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Quest).ToList();
        Assert.Multiple(() => {
            Assert.That(session.Quest.TryGetQuest(GuildQuest, out Quest? quest) && quest.State == QuestState.Started, Is.True);
            Assert.That(sent.Any(packet => packet[2] == 2 && BitConverter.ToInt32(packet, 3) == GuildQuest), Is.True);
        });
    }

    // At login the new quests go out with the quest list (Quest 0x15 drops every quest the client held,
    // questmanager_2.cpp:948-958), so the login start sends nothing of its own.
    [Test]
    public void StartAutoQuests_WithoutNotify_HoldsAndSendsNothing() {
        _ = session.QuestMetadata.GetQuests();
        QuestMetadata metadata = TestGameSession.QuestData(GuildQuest);
        test.Register(metadata with { Basic = metadata.Basic with { AutoStart = true } });
        test.TakeSent();
        session.Quest.StartAutoQuests(notify: false);
        Assert.Multiple(() => {
            Assert.That(session.Quest.TryGetQuest(GuildQuest, out Quest? quest) && quest.State == QuestState.Started, Is.True);
            Assert.That(test.TakeSentOps(), Does.Not.Contain(SendOp.Quest));
        });
    }

    // An auto-start quest absent from the played client is neither created nor sent (QuestManager.Initialize guards
    // with PlayedClientQuests.Known, matching Start and Load).
    [Test]
    public void StartAutoQuests_SkipsQuestNotInPlayedClient() {
        _ = session.QuestMetadata.GetQuests();
        QuestMetadata metadata = TestGameSession.QuestData(GuildQuest);
        test.Register(metadata with { Basic = metadata.Basic with { AutoStart = true, NotInPlayedClient = true } });
        test.TakeSent();
        session.Quest.StartAutoQuests();
        Assert.Multiple(() => {
            Assert.That(session.Quest.TryGetQuest(GuildQuest, out _), Is.False);
            Assert.That(test.TakeSentOps(), Does.Not.Contain(SendOp.Quest));
        });
    }

    // EnterServer starts the auto start quests once their requires can be read (equips, dungeon records, gear score
    // after the stats refresh), after the entry's save and before the quest list.
    [Test]
    public void EnterServer_StartsAutoQuestsBeforeTheListAndAfterTheManagers() {
        string text = System.IO.File.ReadAllText(Path.Combine(RepositoryRoot(), "Maple2.Server.Game", "Session", "GameSession.cs"));
        int start = text.IndexOf("Quest.StartAutoQuests(", StringComparison.Ordinal);
        Assert.Multiple(() => {
            Assert.That(start, Is.GreaterThan(0));
            foreach (string before in new[] { "Item = new ItemManager(", "Dungeon = new DungeonManager(", "if (!EntrySave())", "Stats.Refresh();" }) {
                int at = text.IndexOf(before, StringComparison.Ordinal);
                Assert.That(at, Is.GreaterThan(0).And.LessThan(start), before);
            }
            Assert.That(text.IndexOf("Quest.Load();", StringComparison.Ordinal), Is.GreaterThan(start));
        });
    }

    private static string RepositoryRoot() {
        DirectoryInfo? directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "Maple2.File.Ingest"))) {
            directory = directory.Parent;
        }
        return directory?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    // Accepted at quest npc level 1; the guild then upgrades its npc to 2. The quest is no longer offered, but the
    // held one stays in progress and may still be completed (CanComplete reads only its conditions).
    [Test]
    public void HeldQuest_StaysWhenTheGuildNpcLevelChanges() {
        SetGuild(1);
        QuestMetadata metadata = Register(Require() with { GuildNpcLevel = 1 }, GuildQuest);
        Assume.That(session.Quest.CanStart(metadata), Is.True);
        test.StartQuest(metadata);

        SetGuild(2);
        Assert.Multiple(() => {
            Assert.That(session.Quest.CanStart(metadata), Is.False);
            Assert.That(session.Quest.TryGetQuest(GuildQuest, out Quest? quest) && quest.State == QuestState.Started, Is.True);
            Assert.That(session.Quest.TryGetQuest(GuildQuest, out Quest? held) && session.Quest.CanComplete(held), Is.True);
        });
    }

    // Guild quests (type 6; KR 73000001 daily, 73000050 weekly; vfunc_o10_21, questdata.cpp:376-413): a completed
    // one starts again by its repeat rule as any quest. Before, a completed guild quest never started again.
    [TestCase(2, false)]
    [TestCase(3, true)]
    public void GuildQuest_CompletedStartsAgainByItsRepeat(int repeat, bool weekly) {
        QuestMetadata metadata = TestGameSession.QuestData(weekly ? 73000050 : GuildQuest, QuestType.GuildQuest);
        metadata = metadata with { Basic = metadata.Basic with { Repeat = repeat } };
        var quest = new Quest(metadata) {
            State = QuestState.Completed,
            StartTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 8 * 86400,
        };
        Assert.That(QuestManager.CanStartAgain(quest), Is.True);
    }

    // The wait after joining the guild (questdata.cpp:398-413): a day for a daily guild quest, seven days for a weekly
    // one, from the member's join time; other quest types and repeats wait nothing.
    [TestCase(QuestType.GuildQuest, 2, 3600, false)]
    [TestCase(QuestType.GuildQuest, 2, 86400, true)]
    [TestCase(QuestType.GuildQuest, 3, 2 * 86400, false)]
    [TestCase(QuestType.GuildQuest, 3, 7 * 86400, true)]
    [TestCase(QuestType.GuildQuest, 0, 60, true)]
    [TestCase(QuestType.WorldQuest, 2, 60, true)]
    public void GuildQuest_WaitAfterJoining(QuestType type, int repeat, int joinedAgo, bool canStart) {
        SetGuild(1);
        var info = new PlayerInfo(new CharacterInfo(session.AccountId, session.CharacterId, "a", "", "", Gender.Male, Job.Newbie, 20), "",
            new AchievementInfo(), []) {
            Channel = -1,
        };
        session.Guild.Guild!.Members[session.CharacterId] = new GuildMember {
            GuildId = session.Guild.Guild.Id, Info = info, JoinTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - joinedAgo,
        };
        QuestMetadata metadata = TestGameSession.QuestData(GuildQuest, type);
        metadata = metadata with { Basic = metadata.Basic with { Repeat = repeat }, Require = Require() with { GuildNpcLevel = 1 } };
        test.Register(metadata);
        Assert.That(session.Quest.CanStart(metadata), Is.EqualTo(canStart));
    }
}
