using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Xml;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Database.Storage;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;

namespace Maple2.Server.Tests.Game;

// An item with a skill level tier (skill_levelup_tier_1 to 14) raises the tier's skills: the client casts them at the
// learned level and the tier's (JobSystem::vfunc_1, guess/jobsystem.cpp:193; JobSystemCli::vfunc_5, jobsystemcli.cpp:131),
// and one not learned at the tier's level alone (vfunc_2, :80). The ids are KR ones: tier 1 holds Wizard 10300001.
public class SkillTierCastTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int TierSkill = 10300001;
    private const int SubSkill = 10300002;
    private const int OtherSkill = 10300041;
    private const int RaisedPassive = 10300101; // tier 1, with its buff of the same id
    private const int OtherPassive = 10300102; // no tier
    private const short MaxLevel = 4;

    private long uid;

    private SkillManager Skills => test.Session.Config.Skill;

    private void Enter(short learned, bool table = true, bool passives = false) {
        Start();
        test.EnterMap(TestGameSession.Map(2000001) with {
            Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true),
        });
        SkillMetadata skill = QuestConditionWiringTests.CastSkill(TierSkill);
        skill = skill with {
            Property = skill.Property with { MainType = 2, MaxLevel = MaxLevel },
            Data = skill.Data with {
                Condition = skill.Data.Condition with { Probability = 1f, Gender = Gender.All, PvpZone = PvpZoneApply.Everywhere },
                Motions = [skill.Data.Motions[0], skill.Data.Motions[0]],
            },
        };
        QuestConditionWiringTests.SetSkills(test, new[] { TierSkill, SubSkill, OtherSkill }
            .SelectMany(id => Enumerable.Range(1, MaxLevel + 2).Select(level => skill with { Id = id, Level = (short) level }))
            .Concat(new[] { RaisedPassive, OtherPassive }.SelectMany(id => Enumerable.Range(1, MaxLevel).Select(level => Passive(skill, id, (short) level)))).ToArray());
        StorePassiveBuffs();
        test.SetTable(new JobTable(new Dictionary<JobCode, JobTable.Entry> {
            [JobCode.Newbie] = new(new JobTable.Tutorial(0, 0, 0, [], [], [], []), new Dictionary<SkillRank, JobTable.Skill[]> {
                [SkillRank.Basic] = [new JobTable.Skill(TierSkill, [SubSkill], MaxLevel, 1), new JobTable.Skill(OtherSkill, [], MaxLevel, 1),
                    .. passives ? new[] { new JobTable.Skill(RaisedPassive, [], MaxLevel, 1), new JobTable.Skill(OtherPassive, [], MaxLevel, 1) } : []],
                [SkillRank.Awakening] = [],
            }, []),
        }));
        test.SetTable(new WeaponActionTable([], new Dictionary<int, int[]>())); // no basic attack
        test.SetTable(SkillSetTable.Empty);
        test.SetTable(table ? new SkillTierTable(new Dictionary<int, int[]> { [1] = [10100001, TierSkill, RaisedPassive], [2] = [OtherSkill] }) : SkillTierTable.Empty);
        typeof(ConfigManager).GetField(nameof(ConfigManager.Skill), Any)!.SetValue(test.Session.Config, new SkillManager(test.Session, new SkillBook()));
        Skills.UpdateSkill(TierSkill, learned, learned > 0);
        Skills.UpdateSkill(OtherSkill, learned, learned > 0);
        if (passives) {
            Skills.UpdateSkill(RaisedPassive, learned, learned > 0);
            Skills.UpdateSkill(OtherPassive, learned, learned > 0);
            Skills.UpdatePassiveBuffs();
        }
        test.Session.Player.Stats.Values[BasicAttribute.Health].Current = 100;
        test.TakeSent();
    }

    // A passive that gives its owner the buff of its id and level.
    private static SkillMetadata Passive(SkillMetadata skill, int id, short level) => skill with {
        Id = id,
        Level = level,
        Property = skill.Property with { Type = SkillType.Passive },
        Data = skill.Data with {
            Skills = [new SkillEffectMetadata(1, [new SkillEffectMetadata.Skill(id, level)],
                new SkillEffectMetadataCondition(BuffAttributeTests.Effect(id, DisabledBuffTests.Property).Condition, SkillTargetType.Owner, SkillTargetType.Owner, 1, false), null)],
        },
    };

    private void StorePassiveBuffs() {
        object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(Field.SkillMetadata)!;
        foreach (int id in new[] { RaisedPassive, OtherPassive }) {
            for (short level = 1; level <= MaxLevel; level++) {
                AdditionalEffectMetadata effect = BuffAttributeTests.Effect(id, DisabledBuffTests.Property with { DurationTick = 60_000, MaxCount = 10 }) with { Level = level };
                cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(id, level), effect]);
            }
        }
    }

    private Buff Held(int id) => test.Session.Player.Buffs.EnumerateBuffs(id).Single();

    // The tier's total, as a stats rebuild with the item worn leaves it.
    private void Wear(SpecialAttribute tier, int total) {
        var stat = test.Session.Player.Stats.Values[tier];
        stat.AddTotal(total - stat.Total);
        Skills.RefreshTierLevels();
    }

    private bool Runs(short level, int skillId = TierSkill) => Sends(++uid, level, skillId, 0);

    // Whether the cast is taken at the motion point.
    private bool Sends(long cast, short level, int skillId, byte motionPoint) {
        new SkillHandler { SkillMetadata = Field.SkillMetadata, TableMetadata = null! }.Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(0);
            writer.WriteLong(cast);
            writer.WriteInt((int) Field.FieldTick);
            writer.WriteInt(skillId);
            writer.WriteShort(level);
            writer.WriteByte(motionPoint);
            writer.Write(test.Session.Player.Position);
            writer.Write(Vector3.UnitY);
            writer.Write(Vector3.Zero);
            writer.WriteFloat(0);
            writer.WriteInt(0);
            writer.WriteBool(false);
            writer.WriteLong(0);
            writer.WriteLong(0);
        }));
        return test.Session.Player.ActiveSkills.Get(cast) is { } taken && taken.MotionPoint == motionPoint && taken.Level == level;
    }

    [Test]
    public void ARaisedSkill_RunsAtTheRaisedLevel() {
        Enter(learned: 2);
        Wear(SpecialAttribute.SkillLevelUpTier1, 1);
        Assert.That(Runs(3), Is.True);
    }

    [Test]
    public void AboveTheRaisedLevel_IsRefused() {
        Enter(learned: 2);
        Wear(SpecialAttribute.SkillLevelUpTier1, 1);
        Assert.That(Runs(4), Is.False);
    }

    [Test]
    public void WithoutTheItem_TheRaisedLevelIsRefused() {
        Enter(learned: 2);
        Assert.That(Runs(3), Is.False);
    }

    [Test]
    public void AnotherTier_DoesNotRaiseIt() {
        Enter(learned: 2);
        Wear(SpecialAttribute.SkillLevelUpTier2, 1);
        Assert.That(Runs(3), Is.False);
    }

    [Test]
    public void ASkillNotLearned_RunsAtTheTiersLevel() {
        Enter(learned: 0);
        Wear(SpecialAttribute.SkillLevelUpTier1, 1);
        Assert.That(Runs(1), Is.True);
    }

    // The client still casts at the raised level until the packet of the item taken off is there.
    [Test]
    public void JustAfterTheItemIsTakenOff_TheRaisedLevelStillRuns() {
        Enter(learned: 2);
        Wear(SpecialAttribute.SkillLevelUpTier1, 1);
        Wear(SpecialAttribute.SkillLevelUpTier1, 0);
        Assert.Multiple(() => {
            Assert.That(Runs(3), Is.True);
            Assert.That(Skills.RaisedLevel(TierSkill), Is.EqualTo(2), "the level itself is down at once");
            Assert.That(Skills.RaisedLevel(TierSkill, Field.FieldTick + 60_000), Is.EqualTo(2));
        });
    }

    // The client sends a cast's next motion at the level the cast began at (StateSkill::FUN_1417ee120, stateskill.cpp:2971).
    [Test]
    public void TheItemTakenOffDuringACast_LeavesItsNextMotion() {
        Enter(learned: 2);
        Wear(SpecialAttribute.SkillLevelUpTier1, 1);
        Assert.That(Runs(3), Is.True);
        long cast = uid;
        Wear(SpecialAttribute.SkillLevelUpTier1, 0);
        typeof(FieldManager).GetProperty(nameof(FieldManager.FieldTick), Any)!.SetValue(Field, Field.FieldTick + 2_000);
        Assert.Multiple(() => {
            Assert.That(Sends(cast, 4, TierSkill, 1), Is.False, "not at another level than the cast's");
            Assert.That(Sends(cast, 3, TierSkill, 1), Is.True);
            Assert.That(Sends(++uid, 3, TierSkill, 1), Is.False, "nor without a cast taken before it");
            Assert.That(Runs(3), Is.False, "nor a new cast");
        });
    }

    [Test]
    public void Levels() {
        Enter(learned: 3);
        Wear(SpecialAttribute.SkillLevelUpTier1, 5);
        Assert.Multiple(() => {
            Assert.That(Skills.RaisedLevel(TierSkill), Is.EqualTo(MaxLevel), "up to the skill's highest level");
            Assert.That(Skills.RaisedLevel(SubSkill), Is.EqualTo(MaxLevel), "a sub skill with its main skill");
            Assert.That(Skills.RaisedLevel(OtherSkill), Is.EqualTo(3));
            Assert.That(Skills.RaisedLevel(10100001), Is.Null, "another job's skill");
        });
    }

    // A database ingested before the table was read: nothing is raised.
    [Test]
    public void WithoutTheTable_NothingIsRaised() {
        Enter(learned: 2, table: false);
        Wear(SpecialAttribute.SkillLevelUpTier1, 1);
        Assert.That(Skills.RaisedLevel(TierSkill), Is.EqualTo(2));
    }

    // Only the raised passive's buff changes: putting the item on and off neither stacks nor restarts another one.
    [Test]
    public void ARaisedPassive_LeavesTheOtherPassivesAsTheyAre() {
        Enter(learned: 2, passives: true);
        Buff other = Held(OtherPassive);
        (int Stacks, long Start, long End) before = (other.Stacks, other.StartTick, other.EndTick);

        Wear(SpecialAttribute.SkillLevelUpTier1, 1);
        Assert.That(Held(RaisedPassive).Level, Is.EqualTo(3));
        Wear(SpecialAttribute.SkillLevelUpTier1, 0);
        Wear(SpecialAttribute.SkillLevelUpTier1, 1);
        Assert.Multiple(() => {
            Assert.That(Held(RaisedPassive).Level, Is.EqualTo(3));
            Assert.That(Held(OtherPassive), Is.SameAs(other));
            Assert.That((other.Stacks, other.StartTick, other.EndTick), Is.EqualTo(before));
        });
    }

    // A raised passive at the highest level already: its buff does not change either.
    [Test]
    public void APassiveAtItsHighestLevel_KeepsItsBuff() {
        Enter(learned: MaxLevel, passives: true);
        Buff held = Held(RaisedPassive);
        int stacks = held.Stacks;
        Wear(SpecialAttribute.SkillLevelUpTier1, 1);
        Assert.Multiple(() => {
            Assert.That(Held(RaisedPassive), Is.SameAs(held));
            Assert.That(held.Stacks, Is.EqualTo(stacks));
        });
    }

    // A passive whose own buff changes the tier (no row does): every rebuild its buffs ask for changes the level again.
    [Test]
    public void APassiveThatChangesItsOwnTier_DoesNotLoop() {
        Enter(learned: 2, passives: true);
        int rebuilds = 0;
        var stat = test.Session.Player.Stats.Values[SpecialAttribute.SkillLevelUpTier1];
        test.OnSend = packet => {
            if (TestGameSession.Op(packet) == SendOp.Buff && rebuilds < 200) {
                rebuilds++;
                stat.AddTotal(stat.Total > 0 ? -1 : 1);
                Skills.RefreshTierLevels();
            }
        };
        Wear(SpecialAttribute.SkillLevelUpTier1, 1);
        test.OnSend = null;
        Assert.That(rebuilds, Is.InRange(1, 20));
    }

    // Two tiers with the same skill (KR: 10900061 in tiers 2 and 4) do not add up.
    [Test]
    public void TwoTiersOfOneSkill_TheHigherCounts() {
        var table = new SkillTierTable(new Dictionary<int, int[]> { [2] = [10900061], [4] = [10900061] });
        int[] levels = new int[SkillTierTable.Count];
        levels[1] = 1;
        levels[3] = 2;
        Assert.That(table.Bonus(10900061, levels), Is.EqualTo(2));
    }

    [Test]
    public void TheTableIsRead() {
        var document = new XmlDocument();
        document.LoadXml("""
            <ms2>
                <skillTier id="1" skillIDs="10100001,10200001, 10300001" feature="" />
                <skillTier id="2" skillIDs="10100011" feature="Off" />
                <skillTier id="3" skillIDs="10100151" feature="" />
                <skillTier id="3" skillIDs="10200041" feature="" />
                <skillTier id="" skillIDs="" feature="" />
            </ms2>
            """);
        SkillTierTable table = TableMapper.ReadSkillTiers(document, row => row.GetAttribute("feature") != "Off");
        Assert.Multiple(() => {
            Assert.That(table.Tiers.Keys, Is.EquivalentTo(new[] { 1, 3 }));
            Assert.That(table.Tiers[1], Is.EqualTo(new[] { 10100001, 10200001, 10300001 }));
            Assert.That(table.Tiers[3], Is.EqualTo(new[] { 10200041 }));
        });
    }
}
