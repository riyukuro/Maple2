using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Utils;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;
using ParserCondition = Maple2.File.Parser.Xml.Skill.BeginCondition;

namespace Maple2.Server.Tests.Global;

// The cast rules of the global client that differ from the Korean one's (GlobalCastRules, GlobalSkillKinds). They are
// plain functions, so they are tested in both modes.
public class GlobalCastRulesTests {
    private static SkillMetadataProperty Property(SkillType type, int subType = 0, ActorState state = ActorState.None, string emotion = "", int emotionType = 0) {
        return new SkillMetadataProperty(type, (SkillSubType) subType, default, default, default, state, false, false, false, false, false, false, 0, 1, emotion,
            MainType: GlobalSkillKinds.MainType(type, subType, state, emotion, emotionType));
    }

    [TestCase(SkillType.Active, 0, ActorState.None, "", 0, ExpectedResult = 0)]
    [TestCase(SkillType.Active, 1, ActorState.None, "", 0, ExpectedResult = 1)]
    [TestCase(SkillType.Active, 2, ActorState.None, "", 0, ExpectedResult = 2)]
    [TestCase(SkillType.Active, 4, ActorState.None, "", 0, ExpectedResult = 4)]
    [TestCase(SkillType.Active, 0, ActorState.Glide, "", 0, ExpectedResult = 0)]
    [TestCase(SkillType.Active, 0, ActorState.Climb, "", 0, ExpectedResult = 13)]
    [TestCase(SkillType.Active, 0, ActorState.Hold, "", 0, ExpectedResult = 12)]
    [TestCase(SkillType.Active, 0, ActorState.SwimDash, "", 0, ExpectedResult = 11)]
    [TestCase(SkillType.Passive, 0, ActorState.None, "", 0, ExpectedResult = 6)]
    [TestCase(SkillType.Consumable, 0, ActorState.None, "", 0, ExpectedResult = 3)]
    [TestCase(SkillType.Consumable, 5, ActorState.None, "", 0, ExpectedResult = 5)]
    [TestCase(SkillType.Consumable, 8, ActorState.None, "", 0, ExpectedResult = 17)]
    [TestCase(SkillType.Consumable, 9, ActorState.None, "", 0, ExpectedResult = 18)]
    [TestCase(SkillType.Consumable, 0, ActorState.Glide, "", 0, ExpectedResult = 7)]
    [TestCase(SkillType.Consumable, 0, ActorState.Summon, "", 0, ExpectedResult = 10)]
    [TestCase(SkillType.Active, 0, ActorState.None, "Dance", 1, ExpectedResult = 14)]
    [TestCase(SkillType.Active, 0, ActorState.None, "Dance", 2, ExpectedResult = 15)]
    [TestCase(SkillType.Active, 0, ActorState.None, "", 1, ExpectedResult = 0)] // no emotion named
    public int MainType(SkillType type, int subType, ActorState state, string emotion, int emotionType) {
        return GlobalSkillKinds.MainType(type, subType, state, emotion, emotionType);
    }

    [Test]
    public void OnlyFreeSkillsAndEmotionsNeedNoLearning() {
        Assert.Multiple(() => {
            Assert.That(GlobalSkillKinds.NeedsNoLearning(Property(SkillType.Consumable)), Is.True);
            Assert.That(GlobalSkillKinds.NeedsNoLearning(Property(SkillType.Active, emotion: "Dance", emotionType: 1)), Is.True);
            // Climb and swim dash pass by main type in the Korean client; here they are learned.
            Assert.That(GlobalSkillKinds.NeedsNoLearning(Property(SkillType.Active, state: ActorState.Climb)), Is.False);
            Assert.That(GlobalSkillKinds.NeedsNoLearning(Property(SkillType.Active, state: ActorState.SwimDash)), Is.False);
            Assert.That(GlobalSkillKinds.NeedsNoLearning(Property(SkillType.Active)), Is.False);
        });
    }

    [Test]
    public void ADisabledTypeNamesTheSubType() {
        Assert.That(GlobalCastRules.DisabledType(Property(SkillType.Consumable, 8)), Is.EqualTo(8));
        Assert.That(GlobalCastRules.DisabledType(Property(SkillType.Active, state: ActorState.Climb)), Is.EqualTo(0));
    }

    [Test]
    public void HomeRows() {
        Assert.Multiple(() => {
            Assert.That(GlobalCastRules.HomeRows(Property(SkillType.Active)), Is.EqualTo(new[] { HomePermission.Skill }));
            Assert.That(GlobalCastRules.HomeRows(Property(SkillType.Active, state: ActorState.Climb)), Is.EqualTo(new[] { HomePermission.Climb }));
            Assert.That(GlobalCastRules.HomeRows(Property(SkillType.Active, state: ActorState.Glide)), Is.EqualTo(new[] { HomePermission.AirMount, HomePermission.Skill }));
            Assert.That(GlobalCastRules.HomeRows(Property(SkillType.Consumable, state: ActorState.Glide)), Is.EqualTo(new[] { HomePermission.AirMount }));
            Assert.That(GlobalCastRules.HomeRows(Property(SkillType.Consumable, 5)), Is.EqualTo(new[] { HomePermission.Potion }));
            Assert.That(GlobalCastRules.HomeRows(Property(SkillType.Consumable)), Is.Empty);
        });
    }

    private static readonly BeginCondition Open = new(0, 0, Gender.All, [], 1, 0, 0, 0, false, false, false, true, false, true, [],
        new Dictionary<BasicAttribute, long>(), [], [], [], [], null, null, null, null);

    // A level 10 male Knight with 100 mesos, 50 of each stat, no trophy and no item.
    private static int? Refusal(BeginCondition condition, int skillId = 10100001, bool laterMotion = false, bool survival = false,
            Func<BeginConditionTrophy, bool>? trophy = null, Func<BeginConditionItem, bool>? item = null) {
        return GlobalCastRules.NeedsRefusal(skillId, laterMotion, condition, 10, Gender.Male, JobCode.Knight, 100, survival, trophy ?? (_ => false), item ?? (_ => false), _ => 50);
    }

    [Test]
    public void EachNeedHasItsAnswer() {
        BeginCondition trophies = Open with { NeedTrophies = [new BeginConditionTrophy(22210016, 1)] };
        BeginCondition items = Open with { NeedItems = [new BeginConditionItem(63100501, 3, 1)] };
        Assert.Multiple(() => {
            Assert.That(Refusal(Open), Is.Null);
            Assert.That(Refusal(Open with { Level = 10 }), Is.Null);
            Assert.That(Refusal(Open with { Level = 11 }), Is.EqualTo(0xe2));
            Assert.That(Refusal(Open with { Gender = Gender.Male }), Is.Null);
            Assert.That(Refusal(Open with { Gender = Gender.Female }), Is.EqualTo(0x2d));
            Assert.That(Refusal(Open with { JobCode = [JobCode.Knight] }), Is.Null);
            Assert.That(Refusal(Open with { JobCode = [JobCode.Wizard] }), Is.EqualTo(0x2f));
            Assert.That(Refusal(Open with { Mesos = 100 }), Is.Null);
            Assert.That(Refusal(Open with { Mesos = 101 }), Is.EqualTo(0x34));
            Assert.That(Refusal(Open with { AllowOnSurvival = false }), Is.Null);
            Assert.That(Refusal(Open with { AllowOnSurvival = false }, survival: true), Is.EqualTo(0x52));
            Assert.That(Refusal(trophies), Is.EqualTo(0x59));
            Assert.That(Refusal(trophies, trophy: _ => true), Is.Null);
            Assert.That(Refusal(items), Is.EqualTo(0));
            Assert.That(Refusal(items, item: _ => true), Is.Null);
            Assert.That(Refusal(Open with { Stat = new Dictionary<BasicAttribute, long> { [BasicAttribute.Stamina] = 50 } }), Is.Null);
            Assert.That(Refusal(Open with { Stat = new Dictionary<BasicAttribute, long> { [BasicAttribute.Stamina] = 51 } }), Is.EqualTo(0x30));
            // Spirit is tested elsewhere, with what lowers its cost.
            Assert.That(Refusal(Open with { Stat = new Dictionary<BasicAttribute, long> { [BasicAttribute.Spirit] = 51 } }), Is.Null);
        });
    }

    [Test]
    public void LaterMotionsAndTheUncheckedSkillPass() {
        BeginCondition high = Open with { Level = 99 };
        Assert.That(Refusal(high, laterMotion: true), Is.Null);
        Assert.That(Refusal(high, skillId: SkillCastRules.UncheckedCastSkill), Is.Null);
    }

    [Test]
    public void TargetCount() {
        Assert.Multiple(() => {
            Assert.That(GlobalCastRules.TargetCount(8, 0, 0), Is.EqualTo(8));
            Assert.That(GlobalCastRules.TargetCount(8, 4, 0), Is.EqualTo(4));
            Assert.That(GlobalCastRules.TargetCount(8, 1, 0.3f), Is.EqualTo(4)); // 7 - 2.4, cut
            Assert.That(GlobalCastRules.TargetCount(1, 4, 0), Is.EqualTo(0));
        });
    }

    [Test]
    public void ALevelWithoutARowIsFound() {
        JobSkillState[] tree = [new(1, SkillRank.Basic, 0, 10, 3), new(2, SkillRank.Basic, 0, 10, 0)];
        Assert.That(JobSkillRules.LacksLevel(tree, (id, level) => id == 1 && level == 3), Is.False); // 2 is not learned
        Assert.That(JobSkillRules.LacksLevel(tree, (id, level) => level < 3), Is.True);
    }

    // The begin condition of a level as the global data writes it.
    [Test]
    public void NeedsOfTheData() {
        var serializer = new System.Xml.Serialization.XmlSerializer(typeof(ParserCondition), new System.Xml.Serialization.XmlRootAttribute("beginCondition"));
        using var reader = new System.IO.StringReader("""
            <beginCondition>
                <item id="63100501" rank="3" count="2" />
                <requireEffect code="90000001" />
                <hasNotAdditionalEffectGroup id="10" />
                <requireAchieveCodes id="22210016" /><requireAchieveCodes id="22210017" />
                <requireAchieveGrades grade="1" />
            </beginCondition>
            """);
        var data = (ParserCondition) serializer.Deserialize(reader)!;
        BeginCondition condition = Open.WithGlobalNeeds(data);
        Assert.Multiple(() => {
            Assert.That(condition.NeedItems, Is.EqualTo(new[] { new BeginConditionItem(63100501, 3, 2) }));
            Assert.That(condition.RequireEffects, Is.EqualTo(new[] { 90000001 }));
            Assert.That(condition.NotEffectGroups, Is.EqualTo(new[] { 10 }));
            Assert.That(condition.NeedTrophies, Is.EqualTo(new[] { new BeginConditionTrophy(22210016, 1), new BeginConditionTrophy(22210017, 0) }));
        });
        BeginCondition none = Open.WithGlobalNeeds(new ParserCondition());
        Assert.That((none.NeedItems, none.RequireEffects, none.NotEffectGroups, none.NeedTrophies), Is.EqualTo(((BeginConditionItem[]?) null, (int[]?) null, (int[]?) null, (BeginConditionTrophy[]?) null)));
    }

    // A level the skill lacks: the global client takes the next lower one, the Korean rule places nothing.
    [Test]
    public void AMissingLevelTakesTheNextLowerOne() {
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).BaseType!.GetField("Cache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(skills)!;
        SkillMetadata one = QuestConditionWiringTests.CastSkill(40600231);
        cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(one.Id, (short) 1), one]);
        Assert.Multiple(() => {
            Assert.That(GlobalCastRules.TryGetSkill(true, skills, one.Id, 3, out SkillMetadata? lower), Is.True);
            Assert.That(lower, Is.SameAs(one));
            Assert.That(GlobalCastRules.TryGetSkill(true, skills, one.Id, 0, out _), Is.False);
            Assert.That(GlobalCastRules.TryGetSkill(true, skills, one.Id + 1, 1, out _), Is.False);
            Assert.That(GlobalCastRules.TryGetSkill(false, skills, one.Id, 1, out _), Is.True);
            Assert.That(GlobalCastRules.TryGetSkill(false, skills, one.Id, 2, out _), Is.False);
        });
    }

    // A glide that is not free needs a skill book or a skill set that gives it (vfunc_2, 0x14057cc50). Before, any player's
    // client could send one: 13 of the global data are in no job's tree, and a glide of the global client names no item.
    [Test]
    public void AGlideThatIsNotFreeIsLearned() {
        SkillMetadataProperty glide = Property(SkillType.Active, subType: 7, state: ActorState.Glide);
        Assert.Multiple(() => {
            Assert.That(GlobalCastRules.GlideRefuses(false, false, glide, null, 0, 1), Is.True);
            Assert.That(GlobalCastRules.GlideRefuses(false, false, glide, 1, 0, 1), Is.False);
            Assert.That(GlobalCastRules.GlideRefuses(false, false, glide, 1, 0, 2), Is.True);
            Assert.That(GlobalCastRules.GlideRefuses(false, false, glide, null, 1, 1), Is.False);
            Assert.That(GlobalCastRules.GlideRefuses(true, false, glide, null, 0, 1), Is.False); // a later motion
            Assert.That(GlobalCastRules.GlideRefuses(false, true, glide, null, 0, 1), Is.False); // a tree's: the tree check's
            Assert.That(GlobalCastRules.GlideRefuses(false, false, Property(SkillType.Consumable, state: ActorState.Glide), null, 0, 1), Is.False);
            Assert.That(GlobalCastRules.GlideRefuses(false, false, Property(SkillType.Active), null, 0, 1), Is.False);
        });
    }

    // A skill that needs no learning, and all it turns into, can be cast without a grant.
    [Test]
    public void CastableFromTheFreeSet() {
        var edges = new Dictionary<int, HashSet<int>> { [1] = [2] };
        Assert.That(PlayerSkillSources.Castable(new HashSet<int> { 1 }, edges, [4]).Order(), Is.EqualTo(new[] { 1, 2, 4 }));
    }
}
