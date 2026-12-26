using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Util;
using Maple2.Tools;

namespace Maple2.Server.Tests.Game;

// The hold attack (constants HoldAttackSkillID, KR 10700252) is a skill the client casts by id from a hold for a thief
// (job group 0x46), attached to the held npc (StateHold::FUN_1417cce10, stateholddata.cpp:417-446). The Thief tree lists
// it as a sub skill of 10700251, so a thief whose tree lacks that main skill was refused by the tree check. It passes
// only for a thief, attached, from a hold; the other constants skills (pet summon, return home, one shot) are in no
// tree and the tree check never reached them.
public class HoldAttackCastTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int HoldAttack = 10700252;
    private const int HoldAttackMain = 10700251;
    private const int LearnedMain = 10700001;

    // A thief (or another job) whose tree has the hold attack's main skill at level 0 and another main skill at level 1
    // (a base skill).
    private void Enter(Job job = Job.Thief) {
        Start();
        test.EnterMap(TestGameSession.Map(2000001) with {
            Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true),
        });
        SkillMetadata Skill(int id) {
            SkillMetadata skill = QuestConditionWiringTests.CastSkill(id);
            BeginCondition always = skill.Data.Condition with { Probability = 1f, Gender = Gender.All, PvpZone = PvpZoneApply.Everywhere };
            return skill with { Property = skill.Property with { MainType = 2, MaxLevel = 1 }, Data = skill.Data with { Condition = always } };
        }
        QuestConditionWiringTests.SetSkills(test, Skill(HoldAttack), Skill(HoldAttackMain), Skill(LearnedMain));
        // The job goes in after SetSkills, which builds a skill manager for the session's own job.
        test.Session.Player.Value.Character.Job = job;
        test.SetTable(new JobTable(new Dictionary<JobCode, JobTable.Entry> {
            [job.Code()] = new(new JobTable.Tutorial(0, 0, 0, [], [], [], []), new Dictionary<SkillRank, JobTable.Skill[]> {
                [SkillRank.Basic] = [new JobTable.Skill(HoldAttackMain, [HoldAttack], 1, 1), new JobTable.Skill(LearnedMain, [], 1, 1)],
                [SkillRank.Awakening] = [],
            }, [LearnedMain]),
        }));
        test.SetTable(new WeaponActionTable([], new Dictionary<int, int[]>())); // no basic attack
        typeof(ConfigManager).GetField(nameof(ConfigManager.Skill), Any)!.SetValue(test.Session.Config, new SkillManager(test.Session, new SkillBook()));
        test.Session.Player.Stats.Values[BasicAttribute.Health].Current = 100;
        test.TakeSent();
    }

    private void Cast(int skillId, long uid, bool attached = true) {
        new SkillHandler { SkillMetadata = Field.SkillMetadata, TableMetadata = null! }.Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(0);
            writer.WriteLong(uid);
            writer.WriteInt((int) Field.FieldTick);
            writer.WriteInt(skillId);
            writer.WriteShort(1);
            writer.WriteByte(0);
            writer.Write(test.Session.Player.Position);
            writer.Write(Vector3.UnitY);
            writer.Write(Vector3.Zero);
            writer.WriteFloat(0);
            writer.WriteInt(0);
            writer.WriteBool(false);
            writer.WriteLong(0);
            if (!ClientVersion.IsGms2) {
                writer.WriteLong(0);
            }
            // The attach tail: set only for the hold attack, with the held actor's id and the attach node.
            bool attach = attached && skillId == HoldAttack;
            writer.WriteBool(attach);
            if (attach) {
                writer.WriteInt(1);
                writer.WriteUnicodeString("");
            }
        }));
    }

    private bool Ran(long uid) => test.Session.Player.ActiveSkills.Get(uid) != null;

    [Test]
    public void TheTreeKeepsTheSkillAtLevel0() {
        Enter();
        Assert.That(test.Session.Config.Skill.SkillInfo.InAnyTree(HoldAttack), Is.True);
        Assert.That(test.Session.Config.Skill.SkillInfo.TreeLevel(HoldAttack), Is.EqualTo(0));
        Assert.That(test.Session.ServerTableMetadata.ConstantsTable.HoldAttackSkillID, Is.EqualTo(HoldAttack));
    }

    [Test]
    public void FromAHold_TheHoldAttackRuns() {
        Enter();
        test.Session.Player.State = ActorState.Hold;
        Cast(HoldAttack, 1);
        Assert.That(Ran(1), Is.True);
    }

    // The cast the client repeats while the first plays comes in the hold attack's own state.
    [Test]
    public void InTheHoldAttackState_TheHoldAttackRuns() {
        Enter();
        test.Session.Player.State = ActorState.PcSkill;
        test.Session.Player.SubState = ActorSubState.Skill_HoldAttack;
        Cast(HoldAttack, 1);
        Assert.That(Ran(1), Is.True);
    }

    [Test]
    public void InAnotherSkillState_TheHoldAttackIsRefused() {
        Enter();
        test.Session.Player.State = ActorState.PcSkill;
        test.Session.Player.SubState = ActorSubState.None;
        Cast(HoldAttack, 1);
        Assert.That(Ran(1), Is.False);
    }

    // The client sends the hold attack only for job group 0x46 (StateHold::FUN_1417cce10, StateSkill::FUN_1417f0230).
    [Test]
    public void AnotherJobInAHold_TheHoldAttackIsRefused() {
        Enter(Job.Knight);
        test.Session.Player.State = ActorState.Hold;
        Cast(HoldAttack, 1);
        Assert.That(Ran(1), Is.False);
    }

    // Both client paths attach the record to the held npc, so the attach flag is always set.
    [Test]
    public void UnattachedInAHold_TheHoldAttackIsRefused() {
        Enter();
        test.Session.Player.State = ActorState.Hold;
        Cast(HoldAttack, 1, attached: false);
        Assert.That(Ran(1), Is.False);
    }

    [Test]
    public void WithoutAHold_TheHoldAttackIsRefused() {
        Enter();
        test.Session.Player.State = ActorState.Idle;
        Cast(HoldAttack, 1);
        Assert.That(Ran(1), Is.False);
    }

    // A tree skill the caster has learnt still passes, in a hold or not.
    [Test]
    public void ALearntTreeSkill_StillRuns() {
        Enter();
        Cast(LearnedMain, 1);
        Assert.That(Ran(1), Is.True);
        test.Session.Player.State = ActorState.Hold;
        Cast(LearnedMain, 2);
        Assert.That(Ran(2), Is.True);
    }

    // Another tree skill the caster lacks is not let through by a hold.
    [Test]
    public void AnotherUnlearntTreeSkill_IsRefusedInAHold() {
        Enter();
        test.Session.Player.State = ActorState.Hold;
        Cast(HoldAttackMain, 1);
        Assert.That(Ran(1), Is.False);
    }

    [Test]
    public void Rule() {
        Assert.Multiple(() => {
            Assert.That(SkillCastRules.IsHoldAttackCast(HoldAttack, 1, HoldAttack, true, true, true, 1), Is.True);
            Assert.That(SkillCastRules.IsHoldAttackCast(HoldAttack, 1, HoldAttack, false, true, true, 1), Is.False);
            Assert.That(SkillCastRules.IsHoldAttackCast(HoldAttack, 2, HoldAttack, true, true, true, 1), Is.False);
            Assert.That(SkillCastRules.IsHoldAttackCast(HoldAttackMain, 1, HoldAttack, true, true, true, 1), Is.False);
            // Not a thief, not attached, or attached to no actor.
            Assert.That(SkillCastRules.IsHoldAttackCast(HoldAttack, 1, HoldAttack, true, false, true, 1), Is.False);
            Assert.That(SkillCastRules.IsHoldAttackCast(HoldAttack, 1, HoldAttack, true, true, false, 0), Is.False);
            Assert.That(SkillCastRules.IsHoldAttackCast(HoldAttack, 1, HoldAttack, true, true, true, 0), Is.False);
            // A table without the constant (0) lets nothing through.
            Assert.That(SkillCastRules.IsHoldAttackCast(0, 1, 0, true, true, true, 1), Is.False);
            Assert.That(SkillCastRules.InHold(ActorState.Hold, ActorSubState.None), Is.True);
            Assert.That(SkillCastRules.InHold(ActorState.PcSkill, ActorSubState.Skill_HoldAttack), Is.True);
            Assert.That(SkillCastRules.InHold(ActorState.PcSkill, ActorSubState.None), Is.False);
            Assert.That(SkillCastRules.InHold(ActorState.Idle, ActorSubState.Skill_HoldAttack), Is.False);
            Assert.That(SkillCastRules.TreeRefuses(true, null, 1, 0, true), Is.False);
            Assert.That(SkillCastRules.TreeRefuses(true, null, 1, 0, false), Is.True);
        });
    }
}
