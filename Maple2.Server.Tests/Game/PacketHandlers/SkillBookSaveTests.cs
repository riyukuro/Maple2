using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Tools;
using Maple2.Tools.Extensions;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The skill book's Save Skills: the Job 9 answer that carries the client's "learned" notice, and the SkillBookTree
// save's rank, which the client sends in its own numbering (0 every rank, 1 base job, 2 awakening; the global
// client 0 base job, 1 awakening, 2 every rank).
public class SkillBookSaveTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int SkillId = 10500001;

    // A beginner whose tree has one base-job active skill (not a base skill: it starts at 0 of 10).
    internal static GameSession Setup(TestGameSession test) {
        GameSession session = test.Start();
        ProgressionOrderTests.LoadConfig(test, session);
        test.SetTable(new JobTable(new Dictionary<JobCode, JobTable.Entry> {
            [JobCode.Newbie] = new(new JobTable.Tutorial(0, 0, 0, [], [], [], []), new Dictionary<SkillRank, JobTable.Skill[]> {
                [SkillRank.Basic] = [new JobTable.Skill(SkillId, [], 10, 0)],
                [SkillRank.Awakening] = [],
            }, []),
        }));
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).BaseType!.GetField("Cache", Any)!.GetValue(skills)!;
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty)) with {
            Type = SkillType.Active,
            MaxLevel = 10,
        };
        var level = (SkillMetadataLevel) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataLevel));
        for (short i = 1; i <= property.MaxLevel; i++) {
            cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(SkillId, i), new SkillMetadata(SkillId, i, null, property, null!, level)]);
        }
        typeof(GameSession).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(session, skills);
        typeof(ConfigManager).GetField("hotBars", Any)!.SetValue(session.Config, new List<HotBar> { new() });
        typeof(ConfigManager).GetField("skillPoints", Any)!.SetValue(session.Config, new SkillPoint());
        typeof(ConfigManager).GetField(nameof(ConfigManager.Skill), Any)!.SetValue(session.Config, new SkillManager(session, new SkillBook()));
        test.TakeSent();
        return session;
    }

    private static byte[] JobUpdate(TestGameSession test) {
        byte[] reply = test.TakeSent().Find(packet => TestGameSession.Op(packet) == SendOp.Job)!;
        Assert.That(reply, Is.Not.Null);
        return reply;
    }

    // Job 9 with the skill at level 1: the answer marks it changed once, which is what the client shows the
    // "learned" notice for (CSceneStateGame::OnJob, modes 9 and 11); the same tree again is not a new skill.
    [KmsClientOnly]
    [Test]
    public void Update_FirstPointMarksTheSkillChangedOnce() {
        var test = new TestGameSession();
        GameSession session = Setup(test);
        var handler = new JobHandler();
        // Job 9: count, then id, level, learned.
        IByteReader Request() => TestGameSession.Packet(writer => {
            writer.WriteByte(9);
            writer.WriteInt(1);
            writer.WriteInt(SkillId);
            writer.WriteShort(1);
            writer.WriteBool(true);
        });

        handler.Handle(session, Request());
        byte[] first = JobUpdate(test);
        // op, object id, mode, rank, job code, count, then id, level, changed, learned, extra.
        Assert.That(first.Length, Is.EqualTo(27));
        Assert.That(first[6], Is.EqualTo(9));
        Assert.That(first[15], Is.EqualTo(1));
        Assert.That(BitConverter.ToInt32(first, 16), Is.EqualTo(SkillId));
        Assert.That(BitConverter.ToInt32(first, 20), Is.EqualTo(1));
        Assert.That(first.AsSpan(24, 3).ToArray(), Is.EqualTo(new byte[] { 1, 1, 0 }));

        handler.Handle(session, Request());
        byte[] second = JobUpdate(test);
        Assert.That(second.AsSpan(24, 3).ToArray(), Is.EqualTo(new byte[] { 0, 1, 0 }));
        Assert.That(session.Config.Skill.SkillInfo.GetMainSkill(SkillId)!.Level, Is.EqualTo(1));
        Assert.That(test.Errors, Is.Empty);
    }

    // SkillBookTree 1 for tab 7 with the base-job skill at 3 points. The rank is the client's: 0 and 1 cover the
    // base job, 2 only the awakening. The answer repeats the client's number (it commits that rank of its tree).
    [TestCase(0, true)]
    [TestCase(1, true)]
    [TestCase(2, false)]
    [KmsClientOnly]
    public void Save_ReadsTheClientRank(int clientRank, bool stored) => SaveReadsRank(clientRank, stored);

    [TestCase(0, true)]
    [TestCase(1, false)]
    [TestCase(2, true)]
    public void Save_ReadsTheGlobalClientRank(int clientRank, bool stored) {
        if (!ClientVersion.IsGms2) Assert.Ignore("CLIENT_VERSION=12 needed");
        SaveReadsRank(clientRank, stored);
    }

    private static void SaveReadsRank(int clientRank, bool stored) {
        var test = new TestGameSession();
        GameSession session = Setup(test);
        session.Config.Skill.SkillBook.SkillTabs.Add(new SkillTab("tab") { Id = 7 });
        var tab = new SkillTab("tab") { Id = 7 };
        tab.Skills[SkillId] = 3;

        new SkillBookHandler { BanWordStorage = null! }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(1);
            writer.WriteLong(7);
            writer.WriteLong(7);
            writer.WriteInt(clientRank);
            writer.WriteInt(1);
            writer.WriteClass<SkillTab>(tab);
        }));

        Dictionary<int, int> saved = session.Config.Skill.SkillBook.SkillTabs[0].Skills;
        Assert.That(saved.ContainsKey(SkillId), Is.EqualTo(stored));
        byte[] reply = test.TakeSent().Find(packet => TestGameSession.Op(packet) == SendOp.SkillBookTree)!;
        Assert.That(reply, Is.Not.Null);
        // op, mode 1, active tab, saved tab, rank.
        Assert.That(reply[2], Is.EqualTo(1));
        Assert.That(BitConverter.ToInt64(reply, 11), Is.EqualTo(7));
        Assert.That(BitConverter.ToInt32(reply, 19), Is.EqualTo(clientRank));
    }

    // An unknown rank stores nothing; the answer is the stored tab list (mode 0), as for every refused save.
    [Test]
    public void Save_UnknownRankIsAnsweredWithTheStoredTabs() {
        var test = new TestGameSession();
        GameSession session = Setup(test);
        new SkillBookHandler { BanWordStorage = null! }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(1);
            writer.WriteLong(0);
            writer.WriteLong(0);
            writer.WriteInt(3);
        }));
        Assert.That(Answer(test), Is.EqualTo(0));
    }

    // Job 10 (the skill reset box): one rank alone is offered only with JobChange_01 on; with it off only 0, every
    // rank, resets. Every request is answered once with Job 10 and the stored tree: the client waits for it
    // (uiskillbookautodistributedialog.cpp:979) and before, a refused one got no answer.
    [TestCase(1, true, true)]
    [TestCase(1, false, false)]
    [TestCase(2, false, false)]
    [TestCase(0, false, true)]
    [TestCase(9, true, false)]
    [KmsClientOnly]
    public void Reset_OneRankNeedsJobChange(int clientRank, bool on, bool reset) => ResetOfRank(clientRank, on, reset);

    [TestCase(0, true, true)]
    [TestCase(0, false, false)]
    [TestCase(1, false, false)]
    [TestCase(2, false, true)]
    [TestCase(9, true, false)]
    public void Reset_OneRankOfTheGlobalClient(int clientRank, bool on, bool reset) {
        if (!ClientVersion.IsGms2) Assert.Ignore("CLIENT_VERSION=12 needed");
        ResetOfRank(clientRank, on, reset);
    }

    private static void ResetOfRank(int clientRank, bool on, bool reset) {
        var test = new TestGameSession();
        GameSession session = Setup(test);
        if (!on) {
            test.SetFeaturesOff(JobHandler.RankResetFeature);
        }
        session.Config.Skill.UpdateSkill(SkillId, 3, true);

        new JobHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(10);
            writer.WriteInt(clientRank);
        }));

        byte[][] answers = test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Job).ToArray();
        Assert.Multiple(() => {
            Assert.That(answers, Has.Length.EqualTo(1));
            Assert.That(answers[0][6], Is.EqualTo(10), "Job mode");
            Assert.That(session.Config.Skill.SkillInfo.GetMainSkill(SkillId)!.Level, Is.EqualTo(reset ? 0 : 3));
        });
    }

    // A tab save is the tree the client's simulator checked, so it passes the Job 9 check: points from the level
    // (one a level from 10, up to SkillPointLimitLevel1) plus the extra points (trophies, chapter books), within each
    // skill's max level (10 here). Before, any points were stored and a tab switch put them on the skills.
    private static void Points(TestGameSession test, GameSession session, short level, int trophyPoints) {
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { SkillPointLimitLevel1 = 50, SkillPointLimitLevel2 = 70 });
        session.Player.Value.Character.Level = level;
        var points = new SkillPoint();
        points[SkillPointSource.Trophy][(short) SkillRank.Basic] = trophyPoints;
        typeof(ConfigManager).GetField("skillPoints", Any)!.SetValue(session.Config, points);
    }

    private static void SaveTab7(GameSession session, int points, bool tabExists = true) {
        if (tabExists) {
            session.Config.Skill.SkillBook.SkillTabs.Add(new SkillTab("tab") { Id = 7 });
        }
        var tab = new SkillTab("tab") { Id = 7 };
        tab.Skills[SkillId] = points;
        new SkillBookHandler { BanWordStorage = null! }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(1);
            writer.WriteLong(7);
            writer.WriteLong(7);
            writer.WriteInt(0);
            writer.WriteInt(1);
            writer.WriteClass<SkillTab>(tab);
        }));
    }

    // The mode of the one SkillBookTree answer, -1 for none.
    internal static int Answer(TestGameSession test) {
        byte[][] answers = test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.SkillBookTree).ToArray();
        Assert.That(answers, Has.Length.LessThanOrEqualTo(1));
        return answers.Length == 0 ? -1 : answers[0][2];
    }

    // Level 15 gives 6 points, a trophy 4 more: the skill at its max level 10 is an honest tree and is stored.
    [Test]
    public void Save_AFullTreeFromEverySourceIsStored() {
        var test = new TestGameSession();
        GameSession session = Setup(test);
        Points(test, session, 15, 4);

        SaveTab7(session, 10);

        Assert.That(session.Config.Skill.SkillBook.SkillTabs[0].Skills[SkillId], Is.EqualTo(10));
        Assert.That(Answer(test), Is.EqualTo(1));
    }

    // One point more than level 15 and the trophy give: dropped, nothing stored; the answer is the stored tab list
    // (mode 0), which makes the client drop the tab it sent. Before, no answer came and the window kept it.
    [Test]
    public void Save_MorePointsThanTheCharacterHasIsRefused() {
        var test = new TestGameSession();
        GameSession session = Setup(test);
        Points(test, session, 15, 3);

        SaveTab7(session, 10);

        Assert.That(session.Config.Skill.SkillBook.SkillTabs[0].Skills, Is.Empty);
        Assert.That(Answer(test), Is.EqualTo(0));
    }

    // Past the skill's max level, or below 0: no client tab holds such a count (checked even with no point limits).
    [TestCase(11)]
    [TestCase(-1)]
    [TestCase(70000)]
    public void Save_APointCountOutsideTheSkillIsRefused(int points) {
        var test = new TestGameSession();
        GameSession session = Setup(test);

        SaveTab7(session, points);

        Assert.That(session.Config.Skill.SkillBook.SkillTabs[0].Skills, Is.Empty);
        Assert.That(Answer(test), Is.EqualTo(0));
    }

    // A new tab is checked the same way (before, it was stored as sent, any ids and points).
    [Test]
    public void Save_ANewTabIsCheckedToo() {
        var test = new TestGameSession();
        GameSession session = Setup(test);
        Points(test, session, 12, 0);

        SaveTab7(session, 10, tabExists: false);

        Assert.That(session.Config.Skill.SkillBook.SkillTabs, Is.Empty);
        Assert.That(Answer(test), Is.EqualTo(0));
    }

    // The save names tab 7 as the active one: a refused save leaves tab 3 active, a taken one makes 7 active.
    // Before, the active tab moved before the check, so a refused save still switched it.
    [TestCase(10, 7L)]
    [TestCase(11, 3L)]
    public void Save_ARefusedSaveLeavesTheActiveTab(int points, long active) {
        var test = new TestGameSession();
        GameSession session = Setup(test);
        Points(test, session, 15, 4);
        session.Config.Skill.SkillBook.SkillTabs.Add(new SkillTab("other") { Id = 3 });
        session.Config.Skill.SkillBook.ActiveSkillTabId = 3;

        SaveTab7(session, points);

        Assert.That(session.Config.Skill.SkillBook.ActiveSkillTabId, Is.EqualTo(active));
    }

    // The client sends each skill once; a repeated id is read as the last one instead of throwing.
    [Test]
    public void ReadTab_ARepeatedSkillDoesNotThrow() {
        var tab = TestGameSession.Packet(writer => {
            writer.WriteLong(7);
            writer.WriteUnicodeString("tab");
            writer.WriteInt(2);
            writer.WriteInt(SkillId);
            writer.WriteInt(1);
            writer.WriteInt(SkillId);
            writer.WriteInt(2);
        }).ReadClass<SkillTab>();

        Assert.That(tab.Skills[SkillId], Is.EqualTo(2));
    }
}
