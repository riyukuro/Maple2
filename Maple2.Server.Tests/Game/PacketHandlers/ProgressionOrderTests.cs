using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Model.Game;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The answers of a level up, a prestige level up, a stat point reset and the job script's confirm (Job 2),
// in the order KMS2 sends them.
public class ProgressionOrderTests {
    private static List<SendOp> Only(IEnumerable<SendOp> ops, params SendOp[] kept) {
        return ops.Where(kept.Contains).ToList();
    }

    // The config manager of a test session is not loaded: its session, an empty stat point book and the skill
    // tree of a job table whose beginner row has no skill.
    internal static void LoadConfig(TestGameSession test, GameSession session) {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        test.SetTable(new JobTable(new Dictionary<JobCode, JobTable.Entry> {
            [JobCode.Newbie] = new(new JobTable.Tutorial(0, 0, 0, [], [], [], []), new Dictionary<SkillRank, JobTable.Skill[]> {
                [SkillRank.Basic] = [], [SkillRank.Awakening] = [],
            }, []),
            [JobCode.Knight] = new(new JobTable.Tutorial(0, 0, 0, [], [], [], []), new Dictionary<SkillRank, JobTable.Skill[]> {
                [SkillRank.Basic] = [], [SkillRank.Awakening] = [],
            }, []),
        }));
        typeof(ConfigManager).GetField("session", any)!.SetValue(session.Config, session);
        var limits = new Dictionary<string, int> {
            ["StatPointLimit_str"] = 100, ["StatPointLimit_dex"] = 100, ["StatPointLimit_int"] = 100,
            ["StatPointLimit_luk"] = 100, ["StatPointLimit_hp"] = 100, ["StatPointLimit_cap"] = 100,
        };
        typeof(ConfigManager).GetField("statLimits", any)!.SetValue(session.Config, limits);
        typeof(ConfigManager).GetField("statAttributes", any)!.SetValue(session.Config, new StatAttributes(limits));
        typeof(ConfigManager).GetField("hotBars", any)!.SetValue(session.Config, new List<HotBar>());
        // What a store of the config reads (ConfigManager.Save).
        foreach ((string name, object value) in new (string, object)[] {
                     ("keyBinds", new Dictionary<int, KeyBind>()), ("skillMacros", new List<SkillMacro>()), ("wardrobes", new List<Wardrobe>()),
                     ("favoriteStickers", new List<int>()), ("favoriteDesigners", new List<long>()), ("lapenshards", new Dictionary<LapenshardSlot, int>()),
                     ("skillPoints", new SkillPoint()), (nameof(ConfigManager.GatheringCounts), new Dictionary<int, int>()),
                     (nameof(ConfigManager.GuideRecords), new Dictionary<int, int>()),
                 }) {
            FieldInfo field = typeof(ConfigManager).GetField(name, any) ?? typeof(ConfigManager).GetField($"<{name}>k__BackingField", any)!;
            if (field.GetValue(session.Config) == null) {
                field.SetValue(session.Config, value);
            }
        }
        typeof(ConfigManager).GetField(nameof(ConfigManager.Skill), any)!.SetValue(session.Config, new SkillManager(session, new SkillBook()));
    }

    [Test]
    public void StatReset_SendsTheAllocationThenTheNotice() {
        var test = new TestGameSession();
        GameSession session = test.Start();
        LoadConfig(test, session);
        session.Config.AddStatPoint(AttributePointSource.Quest, 3);
        test.TakeSent();
        var handler = new AttributePointHandler();
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(2);
            writer.WriteByte((byte) BasicAttribute.Strength);
            if (!Maple2.Tools.ClientVersion.IsGms2) writer.WriteInt(2);
        }));
        // The stat block follows each answer in the server; the test session's stats have no actor and send none.
        Assert.That(Only(test.TakeSentOps(), SendOp.AttributePoint, SendOp.Notice, SendOp.Stat),
            Is.EqualTo(new[] { SendOp.AttributePoint }));

        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(3)));

        List<byte[]> sent = test.TakeSent();
        Assert.That(Only(sent.Select(TestGameSession.Op), SendOp.AttributePoint, SendOp.Notice, SendOp.Stat),
            Is.EqualTo(new[] { SendOp.AttributePoint, SendOp.Notice }));
        // AttributePoint 1: the total, then no spent stat.
        byte[] allocation = sent.First(packet => TestGameSession.Op(packet) == SendOp.AttributePoint);
        Assert.That(Convert.ToHexString(allocation.AsSpan(2)), Is.EqualTo("010300000000000000"));

        // The client sends no reset with nothing spent: one is not answered.
        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(3)));
        Assert.That(test.TakeSentOps(), Is.Empty);
        Assert.That(test.Errors, Is.Empty);
    }

    [Test]
    public void LevelUp_SendsTheLevelThenTheSkillTree() {
        var test = new TestGameSession();
        test.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>>(), new Dictionary<int, long> {
            [1] = 100,
            [2] = 100000,
        }));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { characterMaxLevel = 70, UserRevivalPaneltyMinLevel = 10 });
        test.SetTable(new PrestigeLevelRewardTable(new Dictionary<int, PrestigeLevelRewardMetadata>()));
        GameSession session = test.Start();
        LoadConfig(test, session);
        test.TakeSent();

        session.Exp.AddStaticExp(150);

        Assert.That(session.Player.Value.Character.Level, Is.EqualTo(2));
        List<byte[]> sent = test.TakeSent();
        // The penalty clear comes first even under the penalty's min level, the hot bars after the skill tree (the
        // test session's stats send no block between them), the trophies after those.
        List<SendOp> ops = Only(sent.Select(TestGameSession.Op), SendOp.ExpUp, SendOp.RevivalConfirm, SendOp.LevelUp, SendOp.Job, SendOp.KeyTable);
        Assert.That(ops, Is.EqualTo(new[] { SendOp.ExpUp, SendOp.RevivalConfirm, SendOp.LevelUp, SendOp.Job, SendOp.KeyTable }));
        List<SendOp> all = sent.Select(TestGameSession.Op).ToList();
        if (all.Contains(SendOp.Achieve)) {
            Assert.That(all.IndexOf(SendOp.Achieve), Is.GreaterThan(all.IndexOf(SendOp.KeyTable)));
        }
        // The ExpUp's total is the exp left after the level (150 - 100), as KMS2 sends it.
        Assert.That(BitConverter.ToInt64(sent.First(packet => TestGameSession.Op(packet) == SendOp.ExpUp), 13), Is.EqualTo(50));
        byte[] keys = sent.First(packet => TestGameSession.Op(packet) == SendOp.KeyTable);
        Assert.That(keys[2], Is.EqualTo(7));
        // Job: the player's object id, then mode 1.
        byte[] job = sent.First(packet => TestGameSession.Op(packet) == SendOp.Job);
        Assert.That(BitConverter.ToInt32(job, 2), Is.EqualTo(session.Player.ObjectId));
        Assert.That(job[6], Is.EqualTo(1));
        Assert.That(test.Errors, Is.Empty);
    }

    // A gain that takes a level (here the field boss bonus, which goes through the kill path) is sent before the level
    // up, with the exp left after it: KMS2 sends ExpUp, then the death penalty and LevelUp. It came after them.
    [Test]
    public void AGainThatTakesALevel_IsSentBeforeTheLevelUp() {
        var test = new TestGameSession();
        test.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>>(), new Dictionary<int, long> {
            [1] = 100,
            [2] = 100000,
        }));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { characterMaxLevel = 70, UserRevivalPaneltyMinLevel = 10 });
        test.SetTable(new PrestigeLevelRewardTable(new Dictionary<int, PrestigeLevelRewardMetadata>()));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        GameSession session = test.Start();
        LoadConfig(test, session);
        test.TakeSent();

        long gained = session.Exp.AddFieldBossBonusExp(1000, 7001);

        Assert.That(session.Player.Value.Character.Level, Is.EqualTo(2));
        List<byte[]> sent = test.TakeSent();
        Assert.That(Only(sent.Select(TestGameSession.Op), SendOp.ExpUp, SendOp.RevivalConfirm, SendOp.LevelUp),
            Is.EqualTo(new[] { SendOp.ExpUp, SendOp.RevivalConfirm, SendOp.LevelUp }));
        byte[] expUp = sent.First(packet => TestGameSession.Op(packet) == SendOp.ExpUp);
        Assert.That(BitConverter.ToInt64(expUp, 3), Is.EqualTo(gained));
        Assert.That(BitConverter.ToInt64(expUp, 13), Is.EqualTo(gained - 100).And.EqualTo(session.Player.Value.Character.Exp));
        Assert.That(test.Errors, Is.Empty);
    }

    [Test]
    public void PrestigeLevelUp_SendsTheLevelAndTheMissionsFirst() {
        var test = new TestGameSession();
        test.SetTable(new PrestigeLevelAbilityTable(new Dictionary<int, PrestigeLevelAbilityMetadata>()));
        test.SetTable(new PrestigeLevelRewardTable(new Dictionary<int, PrestigeLevelRewardMetadata>()));
        test.SetTable(new PrestigeMissionTable(new Dictionary<int, PrestigeMissionMetadata>()));
        GameSession session = test.Start();
        LoadConfig(test, session);
        test.TakeSent();

        session.Exp.PrestigeLevelUp();

        List<byte[]> sent = test.TakeSent();
        Assert.That(sent.Take(2).Select(TestGameSession.Op), Is.EqualTo(new[] { SendOp.Prestige, SendOp.Prestige }));
        Assert.That(sent.Take(2).Select(packet => packet[2]), Is.EqualTo(new byte[] { 2, 7 }));
        Assert.That(test.Errors, Is.Empty);
    }

    [TestCase(JobCode.Knight, true)]
    [TestCase(JobCode.SoulBinder, true)]
    [TestCase(JobCode.None, false)]
    [TestCase(JobCode.Newbie, false)]
    [TestCase(JobCode.GameMaster, false)]
    [TestCase((JobCode) 250, false)]
    public void OnlyARowWithAJobChangesTheJob(JobCode changeTo, bool expected) {
        Assert.That(JobRules.IsJobChange(changeTo), Is.EqualTo(expected));
    }

    [Test]
    public void TheJobChangeRepeatsTheRowsJobAndLevel() {
        Assert.That(JobRules.AdvanceError(JobCode.Newbie, 10, JobCode.Newbie, 10), Is.Null);
        Assert.That(JobRules.AdvanceError(JobCode.Newbie, 10, JobCode.Newbie, 9), Is.EqualTo(JobError.s_err_job_not_enough_level));
        Assert.That(JobRules.AdvanceError(JobCode.Newbie, 10, JobCode.Knight, 50), Is.EqualTo(JobError.s_err_job_bad_job));
        Assert.That(JobRules.AdvanceError(JobCode.None, 0, JobCode.Knight, 1), Is.Null);
    }

    // Without a job script open the confirm changes nothing.
    [Test]
    public void JobConfirm_WithoutAScriptIsIgnored() {
        var test = new TestGameSession();
        GameSession session = test.Start();
        test.TakeSent();

        new JobHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(2);
            writer.WriteInt(30736);
        }));

        Assert.That(test.TakeSentOps(), Is.Empty);
        Assert.That(session.Player.Value.Character.Job, Is.EqualTo(Job.Newbie));
        Assert.That(test.Errors, Is.Empty);
    }
}
