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
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// A job change (the job script's confirm, an awakening quest, the GM job command: SkillManager.AdvanceJob) keeps every
// held buff and sends the new tree's passives with their buff packets. The retail server sends only those adds (and
// the removes of passives the new tree lacks) after the Job packet, and the client keeps its buff list across the
// change (CSceneStateGame::OnJob touches no buff). Taking every buff off and putting the passives back unsent left
// the client without them while the server held them, so a skill that needs one was refused.
public class JobChangeBuffTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Food = 10999101;          // a buff held before the change (not from the tree)
    private const int BasePassive = 10999200;    // the base job's passive skill, its buff 10999201
    private const int AwakenedPassive = 10999300; // the awakened tree's passive skill, its buff 10999301

    // Every job's two trees: a base passive skill (buff id + 1) and an awakened one, Berserker's those above.
    private static readonly JobCode[] Jobs = Enum.GetValues<JobCode>().Where(code => code is not (JobCode.None or JobCode.Newbie or JobCode.GameMaster)).ToArray();
    private static int BaseOf(JobCode code) => code == JobCode.Berserker ? BasePassive : 10800010 + (int) code * 1000;
    private static int AwakenedOf(JobCode code) => code == JobCode.Berserker ? AwakenedPassive : 10800020 + (int) code * 1000;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private FieldPlayer Player => session.Player;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        FieldManager field = session.Field!;

        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object effects = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(skills)!;
        foreach (int id in Jobs.SelectMany(code => new[] { BaseOf(code) + 1, AwakenedOf(code) + 1 }).Append(Food)) {
            AdditionalEffectMetadata effect = BuffAttributeTests.Effect(id, DisabledBuffTests.Property with { DurationTick = 10000 });
            effects.GetType().GetMethod("AddReplace")!.Invoke(effects, [(effect.Id, effect.Level), effect]);
        }
        object cache = typeof(SkillMetadataStorage).BaseType!.GetField("Cache", Any)!.GetValue(skills)!;
        foreach (int id in Jobs.SelectMany(code => new[] { BaseOf(code), AwakenedOf(code) })) {
            cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(id, (short) 1), Passive(id, id + 1)]);
        }
        typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(field, skills);
        typeof(GameSession).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(session, skills);
        typeof(FieldManager).GetField(nameof(FieldManager.FieldActor), Any)!.SetValue(field, new FieldActor(field, 99, field.Metadata, null!));
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(Player, field);

        var none = new JobTable.Tutorial(0, 0, 0, [], [], [], []);
        var entries = new Dictionary<JobCode, JobTable.Entry> {
            [JobCode.Newbie] = new(none, new Dictionary<SkillRank, JobTable.Skill[]> {
                [SkillRank.Basic] = [], [SkillRank.Awakening] = [],
            }, []),
        };
        foreach (JobCode code in Jobs) {
            entries[code] = new(none, new Dictionary<SkillRank, JobTable.Skill[]> {
                [SkillRank.Basic] = [new JobTable.Skill(BaseOf(code), [], 1, 0)],
                [SkillRank.Awakening] = [new JobTable.Skill(AwakenedOf(code), [], 1, 0)],
            }, [BaseOf(code), AwakenedOf(code)]);
        }
        test.SetTable(new JobTable(entries));
        typeof(ConfigManager).GetField(nameof(ConfigManager.Skill))!.SetValue(session.Config, new SkillManager(session, new SkillBook()));
        typeof(ConfigManager).GetField("session", Any)!.SetValue(session.Config, session);
        typeof(ConfigManager).GetField("skillPoints", Any)!.SetValue(session.Config, new SkillPoint());
        typeof(ConfigManager).GetField("hotBars", Any)!.SetValue(session.Config, new List<HotBar>());

        Player.Buffs.AddBuff(Player, Player, Food, 1, 1000);
        test.TakeSent();
    }

    // A passive skill whose level gives the buff to its owner.
    private static SkillMetadata Passive(int id, int buffId) {
        var always = new BeginCondition(0, 0, Gender.All, [], 1, 0, 0, 0, false, false, false, true, false, true, [],
            new Dictionary<BasicAttribute, long>(), [], [], [], [], null, null, null, null);
        var effect = new SkillEffectMetadata(0, [new SkillEffectMetadata.Skill(buffId, 1)],
            new SkillEffectMetadataCondition(always, SkillTargetType.Owner, SkillTargetType.Owner, 1, false), null);
        return new SkillMetadata(id, 1, null,
            (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty)) with { Type = SkillType.Passive, MaxLevel = 1 },
            (SkillMetadataState) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataState)),
            (SkillMetadataLevel) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataLevel)) with { Skills = [effect], Motions = [] });
    }

    // The own Buff packets sent since the last call: (mode, effect id; 0 for a remove).
    private List<(byte Mode, int Id)> SentBuffs() => test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Buff).Select(packet => {
        var reader = new Maple2.PacketLib.Tools.ByteReader(packet, 2);
        byte mode = reader.ReadByte();
        if (mode != 0) {
            return (mode, 0);
        }
        reader.ReadInt(); // owner
        reader.ReadInt(); // key
        reader.ReadInt(); // caster
        reader.ReadInt(); // start
        reader.ReadInt(); // end
        return (mode, reader.ReadInt());
    }).ToList();

    // The Job and Buff packets sent since the last call, in order: (op, buff mode, effect id). A remove names its buff by
    // key, looked up in the buffs held before the change.
    private List<(SendOp Op, byte Mode, int Id)> SentJobAndBuffs(IReadOnlyDictionary<int, int> heldKeys) => test.TakeSent()
        .Where(packet => TestGameSession.Op(packet) is SendOp.Buff or SendOp.Job).Select(packet => {
            if (TestGameSession.Op(packet) == SendOp.Job) {
                return (SendOp.Job, (byte) 0, 0);
            }
            var reader = new Maple2.PacketLib.Tools.ByteReader(packet, 2);
            byte mode = reader.ReadByte();
            reader.ReadInt(); // owner
            int key = reader.ReadInt();
            if (mode != 0) {
                return (SendOp.Buff, mode, heldKeys.GetValueOrDefault(key));
            }
            reader.ReadInt(); // caster
            reader.ReadInt(); // start
            reader.ReadInt(); // end
            return (SendOp.Buff, mode, reader.ReadInt());
        }).ToList();

    private Dictionary<int, int> HeldKeys() => Player.Buffs.EnumerateBuffs().ToDictionary(buff => buff.ObjectId, buff => buff.Id);

    private IEnumerable<int> Held() => Player.Buffs.EnumerateBuffs().Select(buff => buff.Id).Order();

    [Test]
    public void AJobChangeKeepsTheHeldBuffsAndSendsTheNewPassive() {
        session.Config.Skill.AdvanceJob(Job.Berserker);

        Assert.That(Held(), Is.EqualTo(new[] { Food, BasePassive + 1 }));
        Assert.That(SentBuffs(), Is.EqualTo(new[] { ((byte) 0, BasePassive + 1) }), "one add, no remove");
    }

    [Test]
    public void AnAwakeningKeepsTheBasePassiveAndSendsOnlyTheAwakenedOne() {
        session.Config.Skill.AdvanceJob(Job.Berserker);
        test.TakeSent();

        session.Config.Skill.AdvanceJob(Job.BerserkerII);

        Assert.That(Held(), Is.EqualTo(new[] { Food, BasePassive + 1, AwakenedPassive + 1 }));
        Assert.That(SentBuffs(), Is.EqualTo(new[] { ((byte) 0, AwakenedPassive + 1) }), "the held base passive is not sent again");
    }

    // Every job, every kind of change: the first job, its awakening, the GM command to another job's awakened tree, and
    // back to Beginner. Each sends the Job packet first (as the retail server does), then a Buff add for each passive
    // the new tree gives that was not held and a Buff remove for each held passive the new tree lacks, and nothing for
    // the other held buffs, which stay.
    [TestCaseSource(nameof(Jobs))]
    public void EveryJobChangeSendsTheJobThenOnlyThePassiveChanges(JobCode code) {
        JobCode other = Jobs[(Array.IndexOf(Jobs, code) + 1) % Jobs.Length];
        int Buff(int skill) => skill + 1;
        var steps = new (Job Job, int[] Held, int[] Added, int[] Removed)[] {
            ((Job) ((int) code * 10), [Food, Buff(BaseOf(code))], [Buff(BaseOf(code))], []),
            ((Job) ((int) code * 10 + 1), [Food, Buff(BaseOf(code)), Buff(AwakenedOf(code))], [Buff(AwakenedOf(code))], []),
            ((Job) ((int) other * 10 + 1), [Food, Buff(BaseOf(other)), Buff(AwakenedOf(other))],
                [Buff(BaseOf(other)), Buff(AwakenedOf(other))], [Buff(BaseOf(code)), Buff(AwakenedOf(code))]),
            (Job.Newbie, [Food], [], [Buff(BaseOf(other)), Buff(AwakenedOf(other))]),
        };
        foreach ((Job job, int[] held, int[] added, int[] removed) in steps) {
            Dictionary<int, int> keys = HeldKeys();
            session.Config.Skill.AdvanceJob(job);

            List<(SendOp Op, byte Mode, int Id)> sent = SentJobAndBuffs(keys);
            Assert.Multiple(() => {
                Assert.That(Held(), Is.EqualTo(held.Order()), $"{job}: held");
                Assert.That(sent.FirstOrDefault().Op, Is.EqualTo(SendOp.Job), $"{job}: the Job packet first");
                Assert.That(sent.Count(packet => packet.Op == SendOp.Job), Is.EqualTo(1), $"{job}: one Job packet");
                Assert.That(sent.Where(packet => packet is { Op: SendOp.Buff, Mode: 0 }).Select(packet => packet.Id).Order(),
                    Is.EqualTo(added.Order()), $"{job}: adds");
                Assert.That(sent.Where(packet => packet is { Op: SendOp.Buff, Mode: 1 }).Select(packet => packet.Id).Order(),
                    Is.EqualTo(removed.Order()), $"{job}: removes");
                Assert.That(sent.Count(packet => packet is { Op: SendOp.Buff, Mode: > 1 }), Is.Zero, $"{job}: no other buff packet");
            });
        }
    }
}
