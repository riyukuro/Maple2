using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Xml;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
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
    private const short MaxLevel = 4;

    private long uid;

    private SkillManager Skills => test.Session.Config.Skill;

    private void Enter(short learned, bool table = true) {
        Start();
        test.EnterMap(TestGameSession.Map(2000001) with {
            Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true),
        });
        SkillMetadata skill = QuestConditionWiringTests.CastSkill(TierSkill);
        skill = skill with {
            Property = skill.Property with { MainType = 2, MaxLevel = MaxLevel },
            Data = skill.Data with { Condition = skill.Data.Condition with { Probability = 1f, Gender = Gender.All, PvpZone = PvpZoneApply.Everywhere } },
        };
        QuestConditionWiringTests.SetSkills(test, new[] { TierSkill, SubSkill, OtherSkill }
            .SelectMany(id => Enumerable.Range(1, MaxLevel + 2).Select(level => skill with { Id = id, Level = (short) level })).ToArray());
        test.SetTable(new JobTable(new Dictionary<JobCode, JobTable.Entry> {
            [JobCode.Newbie] = new(new JobTable.Tutorial(0, 0, 0, [], [], [], []), new Dictionary<SkillRank, JobTable.Skill[]> {
                [SkillRank.Basic] = [new JobTable.Skill(TierSkill, [SubSkill], MaxLevel, 1), new JobTable.Skill(OtherSkill, [], MaxLevel, 1)],
                [SkillRank.Awakening] = [],
            }, []),
        }));
        test.SetTable(new WeaponActionTable([], new Dictionary<int, int[]>())); // no basic attack
        test.SetTable(SkillSetTable.Empty);
        test.SetTable(table ? new SkillTierTable(new Dictionary<int, int[]> { [1] = [10100001, TierSkill], [2] = [OtherSkill] }) : SkillTierTable.Empty);
        typeof(ConfigManager).GetField(nameof(ConfigManager.Skill), Any)!.SetValue(test.Session.Config, new SkillManager(test.Session, new SkillBook()));
        Skills.UpdateSkill(TierSkill, learned, learned > 0);
        Skills.UpdateSkill(OtherSkill, learned, learned > 0);
        test.Session.Player.Stats.Values[BasicAttribute.Health].Current = 100;
        test.TakeSent();
    }

    // The tier's total, as a stats rebuild with the item worn leaves it.
    private void Wear(SpecialAttribute tier, int total) {
        var stat = test.Session.Player.Stats.Values[tier];
        stat.AddTotal(total - stat.Total);
        Skills.RefreshTierLevels();
    }

    private bool Runs(short level, int skillId = TierSkill) {
        long cast = ++uid;
        new SkillHandler { SkillMetadata = Field.SkillMetadata, TableMetadata = null! }.Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(0);
            writer.WriteLong(cast);
            writer.WriteInt((int) Field.FieldTick);
            writer.WriteInt(skillId);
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
        return test.Session.Player.ActiveSkills.Get(cast) != null;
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
