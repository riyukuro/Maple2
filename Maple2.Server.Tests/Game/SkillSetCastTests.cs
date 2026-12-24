using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Database.Storage;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// A tree skill the caster's current skill set holds is cast at the set's level (JobSystemCli::vfunc_1 and vfunc_2,
// jobsystemcli.cpp:58-121). The ids are KR ones: set 99910231 (table/skillset.xml), which effect 99910231 gives,
// holds Wizard tree skills 10300001, 10300041, 10300081, 10300131, 10300021 and 10300011 at level 1.
public class SkillSetCastTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int TreeSkill = 10300001;
    private const int WizardSet = 99910231;

    private static SkillSetTable Sets() => new(new Dictionary<int, SkillSetTable.Entry> {
        [WizardSet] = new(WizardSet,
            [new(10300001, 1), new(10300041, 1), new(10300081, 1), new(10300131, 1), new(10300021, 1), new(10300011, 1)], []),
        [99910050] = new(99910050, [new(99910221, 1)], [new(99910224, 1)]),
        [99930041] = new(99930041, [new(90001159, 1)], []),
    });

    // A player whose job tree has the skill at level 0 (not learnt), and the KR sets.
    private void Enter() {
        Start();
        test.EnterMap(TestGameSession.Map(2000001) with {
            Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true),
        });
        SkillMetadata skill = QuestConditionWiringTests.CastSkill(TreeSkill);
        BeginCondition always = skill.Data.Condition with { Probability = 1f, Gender = Gender.All, PvpZone = PvpZoneApply.Everywhere };
        skill = skill with { Property = skill.Property with { MainType = 2, MaxLevel = 10 }, Data = skill.Data with { Condition = always } };
        // Level 2 too: a cast above the set's level is refused by the tree check, not for a missing level.
        QuestConditionWiringTests.SetSkills(test, skill, skill with { Level = 2 });
        test.SetTable(new JobTable(new Dictionary<JobCode, JobTable.Entry> {
            [JobCode.Newbie] = new(new JobTable.Tutorial(0, 0, 0, [], [], [], []), new Dictionary<SkillRank, JobTable.Skill[]> {
                [SkillRank.Basic] = [new JobTable.Skill(TreeSkill, [], 10, 1)],
                [SkillRank.Awakening] = [],
            }, []),
        }));
        test.SetTable(new WeaponActionTable([], new Dictionary<int, int[]>())); // no basic attack
        typeof(ConfigManager).GetField(nameof(ConfigManager.Skill), Any)!.SetValue(test.Session.Config, new SkillManager(test.Session, new SkillBook()));
        test.SetTable(Sets());
        test.Session.Player.Stats.Values[BasicAttribute.Health].Current = 100;
        test.TakeSent();
    }

    private void Cast(short level = 1) {
        new SkillHandler { SkillMetadata = Field.SkillMetadata, TableMetadata = null! }.Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(0);
            writer.WriteLong(1);
            writer.WriteInt((int) Field.FieldTick);
            writer.WriteInt(TreeSkill);
            writer.WriteShort(level);
            writer.WriteByte(0);
            writer.Write(test.Session.Player.Position);
            writer.Write(Vector3.UnitY);
            writer.Write(Vector3.Zero);
            writer.WriteFloat(0);
            writer.WriteInt(0);
            writer.WriteBool(false);
            writer.WriteLong(0);
            writer.WriteLong(0);
        }));
    }

    private bool Ran() => test.Session.Player.ActiveSkills.Get(1) != null;

    // KR effect 99910231 (additional/999.xml): <Basic skillSetID="99910231"/>, cleared at logout and on leaving the field.
    private void HoldEffect() {
        AdditionalEffectMetadata effect = BuffAttributeTests.Effect(WizardSet, DisabledBuffTests.Property with {
            DurationTick = 60000000, RemoveOnLogout = true, RemoveOnLeaveField = true, SkillSetId = WizardSet,
        });
        object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(Field.SkillMetadata)!;
        cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(effect.Id, effect.Level), effect]);
        Assert.That(test.Session.Player.Buffs.AddBuff(test.Session.Player, test.Session.Player, WizardSet, 1, Field.FieldTick), Is.True);
    }

    [Test]
    public void HoldingTheEffect_HoldsItsSet_AndTheTreeSkillRuns() {
        Enter();
        HoldEffect();
        Assert.That(test.Session.SkillSets.Current, Is.EqualTo(WizardSet));
        Cast();
        Assert.That(Ran(), Is.True);
    }

    [Test]
    public void TheEffectTakenOff_TakesItsSetOff() {
        Enter();
        HoldEffect();
        test.Session.Player.Buffs.Remove(WizardSet, test.Session.Player.ObjectId);
        Assert.That(test.Session.SkillSets.Current, Is.EqualTo(0));
        Cast();
        Assert.That(Ran(), Is.False);
    }

    // The ridee's set is held from the get-on to the ride-off (MyPC::vfunc_120 and vfunc_121).
    [Test]
    public void TheRide_HoldsItsSetUntilTheRideOff() {
        Enter();
        var metadata = new RideMetadata(99910030, "", new RideMetadataBasic(RideOnType.Battle, 99910030, 0, 0, false, 0, 0),
            new RideMetadataSpeed(1, 1, 1, 1), new Dictionary<BasicAttribute, long>());
        test.Session.Ride.Ride = new Ride(test.Session.Player.ObjectId, metadata, new RideOnActionBattle(metadata.Id, 1, 0, 1));
        Assert.That(test.Session.SkillSets.Current, Is.EqualTo(99910030));
        test.Session.Ride.Ride = null;
        Assert.That(test.Session.SkillSets.Current, Is.EqualTo(0));
    }

    [Test]
    public void TreeSkillAtLevel0_IsRefusedWithoutASet() {
        Enter();
        Assert.That(test.Session.Config.Skill.SkillInfo.TreeLevel(TreeSkill), Is.EqualTo(0));
        Cast();
        Assert.That(Ran(), Is.False);
    }

    [Test]
    public void TreeSkillAtLevel0_RunsAtTheLevelOfTheHeldSet() {
        Enter();
        test.Session.SkillSets.Add(WizardSet);
        Cast();
        Assert.That(Ran(), Is.True);
    }

    [Test]
    public void AboveTheLevelOfTheHeldSet_IsRefused() {
        Enter();
        test.Session.SkillSets.Add(WizardSet);
        Cast(2);
        Assert.That(Ran(), Is.False);
    }

    // Only the current (last added) set gives skills: one added after the Wizard set hides it until it is taken off.
    [Test]
    public void OnlyTheCurrentSetCounts() {
        Enter();
        test.Session.SkillSets.Add(WizardSet);
        test.Session.SkillSets.Add(99930041);
        Cast();
        Assert.That(Ran(), Is.False);
        test.Session.SkillSets.Remove(99930041);
        Cast();
        Assert.That(Ran(), Is.True);
    }

    [Test]
    public void Rule() {
        Assert.Multiple(() => {
            // 10300001 at tree 0, set 1: allowed at level 1, not above it.
            Assert.That(SkillCastRules.TreeRefuses(true, 0, 1, 1), Is.False);
            Assert.That(SkillCastRules.TreeRefuses(true, 0, 2, 1), Is.True);
            Assert.That(SkillCastRules.TreeRefuses(true, null, 1, 1), Is.False);
            // No set: the tree's rule.
            Assert.That(SkillCastRules.TreeRefuses(true, 0, 1, 0), Is.True);
            Assert.That(SkillCastRules.TreeRefuses(true, 3, 3, 0), Is.False);
            // A tree level above the set's still counts.
            Assert.That(SkillCastRules.TreeRefuses(true, 4, 3, 1), Is.False);
            Assert.That(SkillCastRules.TreeRefuses(false, null, 5, 0), Is.False);
        });
    }

    // CSkillSet::GetSkillLevel: the skills, then the learn skills; 0 for another skill or set.
    [Test]
    public void SetLevel() {
        SkillSetTable sets = Sets();
        Assert.Multiple(() => {
            Assert.That(sets.Level(WizardSet, 10300011), Is.EqualTo(1));
            Assert.That(sets.Level(WizardSet, 10300002), Is.EqualTo(0));
            Assert.That(sets.Level(99910050, 99910224), Is.EqualTo(1));
            Assert.That(sets.Level(99999999, 10300001), Is.EqualTo(0));
            Assert.That(sets.Level(0, 10300001), Is.EqualTo(0));
        });
    }

    // CSkillSystem::AddSkillSet/RemoveSkillSet: the last set left is the current one; a removal takes the first entry.
    [Test]
    public void Stack() {
        var stack = new SkillSetStack();
        stack.Add(0);
        Assert.That(stack.Current, Is.EqualTo(0));
        stack.Add(1);
        stack.Add(2);
        stack.Add(1);
        Assert.That(stack.Current, Is.EqualTo(1));
        stack.Remove(1);
        Assert.That(stack.Current, Is.EqualTo(1), "the first 1 went, the last stays");
        stack.Remove(1);
        Assert.That(stack.Current, Is.EqualTo(2));
        stack.Remove(3);
        stack.Remove(2);
        Assert.That(stack.Current, Is.EqualTo(0));
    }
}
