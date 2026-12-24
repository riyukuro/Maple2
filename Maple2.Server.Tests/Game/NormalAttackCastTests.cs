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

namespace Maple2.Server.Tests.Game;

// The basic attack is the skill of the weapon held (weaponaction.xml normalAttack), which the client casts by id on the
// attack key, learnt or not (PC::GetNormalAttackSkillId, pc.cpp:2877), and its jump skill in a jump. The GMS2 trees of the
// Rune Blade and the Soul Binder list theirs, so a character whose tree is empty was refused its basic attack.
public class NormalAttackCastTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int NormalAttack = 1000001;
    private const int NormalAttackSub = 1000003;
    private const int NormalAttackJump = 1000011;
    private const int OtherMain = 10900001;

    // A Rune Blade with an empty tree: the job lists the basic attack, its jump skill and another skill, all at level 0.
    private void Enter(int handsAttack = NormalAttack) {
        Start();
        test.EnterMap(TestGameSession.Map(2000001) with {
            Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true),
        });
        SkillMetadata Skill(int id, int jump = 0) {
            SkillMetadata skill = QuestConditionWiringTests.CastSkill(id);
            BeginCondition always = skill.Data.Condition with { Probability = 1f, Gender = Gender.All, PvpZone = PvpZoneApply.Everywhere };
            return skill with { Property = skill.Property with { MainType = 2, MaxLevel = 1, JumpSkillId = jump }, Data = skill.Data with { Condition = always } };
        }
        QuestConditionWiringTests.SetSkills(test, Skill(NormalAttack, NormalAttackJump), Skill(NormalAttackSub), Skill(NormalAttackJump), Skill(OtherMain));
        test.Session.Player.Value.Character.Job = Job.RuneBlader;
        test.SetTable(new JobTable(new Dictionary<JobCode, JobTable.Entry> {
            [Job.RuneBlader.Code()] = new(new JobTable.Tutorial(0, 0, 0, [], [], [], []), new Dictionary<SkillRank, JobTable.Skill[]> {
                [SkillRank.Basic] = [
                    new JobTable.Skill(NormalAttack, [NormalAttackSub], 1, 1), new JobTable.Skill(NormalAttackJump, [], 1, 1), new JobTable.Skill(OtherMain, [], 1, 1),
                ],
                [SkillRank.Awakening] = [],
            }, []),
        }));
        test.SetTable(new WeaponActionTable([new WeaponActionTable.Action(0, 0, handsAttack)], new Dictionary<int, int[]>()));
        typeof(ConfigManager).GetField(nameof(ConfigManager.Skill), Any)!.SetValue(test.Session.Config, new SkillManager(test.Session, new SkillBook()));
        test.Session.Player.Stats.Values[BasicAttribute.Health].Current = 100;
        test.TakeSent();
    }

    private bool Ran(int skillId) {
        new SkillHandler { SkillMetadata = Field.SkillMetadata, TableMetadata = null! }.Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(0);
            writer.WriteLong(1);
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
            writer.WriteLong(0);
            writer.WriteBool(false);
        }));
        return test.Session.Player.ActiveSkills.Get(1) != null;
    }

    [TestCase(NormalAttack, true)]
    [TestCase(NormalAttackJump, true)]
    [TestCase(NormalAttackSub, false)]
    [TestCase(OtherMain, false)]
    public void WithAnEmptyTree_OnlyTheBasicAttackRuns(int skillId, bool runs) {
        Enter();
        Assert.That(test.Session.Config.Skill.SkillInfo.InAnyTree(skillId), Is.True);
        Assert.That(test.Session.Config.Skill.SkillInfo.TreeLevel(skillId), Is.EqualTo(0));
        Assert.That(Ran(skillId), Is.EqualTo(runs));
    }

    // The exception is the attack of the weapon held, not of the job.
    [TestCase(NormalAttack)]
    [TestCase(NormalAttackJump)]
    public void WithAnotherWeapon_ItIsRefused(int skillId) {
        Enter(handsAttack: 1);
        Assert.That(Ran(skillId), Is.False);
    }

    [Test]
    public void TheRule() {
        Assert.Multiple(() => {
            Assert.That(SkillCastRules.IsNormalAttackCast(NormalAttack, 1, NormalAttack, NormalAttackJump), Is.True);
            Assert.That(SkillCastRules.IsNormalAttackCast(NormalAttackJump, 1, NormalAttack, NormalAttackJump), Is.True);
            Assert.That(SkillCastRules.IsNormalAttackCast(NormalAttack, 2, NormalAttack, NormalAttackJump), Is.False);
            Assert.That(SkillCastRules.IsNormalAttackCast(OtherMain, 1, NormalAttack, 0), Is.False);
            // No action for the hands, or no jump skill: 0 lets nothing through.
            Assert.That(SkillCastRules.IsNormalAttackCast(0, 1, 0, 0), Is.False);
            Assert.That(SkillCastRules.IsNormalAttackCast(NormalAttackJump, 1, 0, NormalAttackJump), Is.False);
        });
    }

    [Test]
    public void TheAttackOfTheHands_IsTheActionsOrTheBareHands() {
        var table = new WeaponActionTable([new WeaponActionTable.Action(0, 0, 1), new WeaponActionTable.Action(54, 0, NormalAttack)],
            new Dictionary<int, int[]> { [54] = [0] });
        Assert.Multiple(() => {
            Assert.That(table.NormalAttack(54, 0), Is.EqualTo(NormalAttack));
            Assert.That(table.NormalAttack(54, 41), Is.EqualTo(NormalAttack));
            Assert.That(table.NormalAttack(99, 0), Is.EqualTo(1));
            Assert.That(new WeaponActionTable([], new Dictionary<int, int[]>()).NormalAttack(54, 0), Is.EqualTo(0));
        });
    }
}
