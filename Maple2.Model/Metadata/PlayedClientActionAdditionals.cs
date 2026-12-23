using System.Globalization;
using System.Xml;
using Maple2.Model.Enum;

namespace Maple2.Model.Metadata;

// The effects the played client's skill data (skilldata/<nnn>.xml) gives a skill's level and its attacks: the
// <actionAdditional> rows of a <level> and of each <motion>'s <attack>, which the client loads into the skill's
// SkillActionAdditional list (m_vAdditional). The data pack's skill/ data gives most of them as conditionSkill rows
// with the same effect id; the ingest gives those the client's values and adds the ones the pack lacks (SkillMapper).
// The beginCondition is read as the client reads it (SkillBeginCondition::Load): probability, allowBattleRidingState,
// onlyBattleRidingState and useTargetCountFactor, and the first <caster> and <target> with their buff test
// (SkillHasBuffCondition::Load: one hasBuffID, hasBuffCount, hasBuffOwner, hasNotBuffID and hasNotBuffOwner). A row
// whose condition has any other field or child is counted as unsupported and left out. useTargetCountFactor is read
// by the client (SkillBeginCondition::Load, skilloverlapcompare.cpp:392) but nothing in the client source uses the
// value: the server's proc roll does (SkillCastRules.TargetCountFactor), so it is taken over.
public static class PlayedClientActionAdditionals {
    public readonly record struct Use(int EffectId, short Level, int Target, int Owner, bool OnDamage, int OverlapCount, int LinkSkillId,
                                      bool AllowOnBattleMount, float Probability, bool OnlyOnBattleMount = false,
                                      BuffTest? CasterTest = null, BuffTest? TargetTest = null, bool UseTargetCountFactor = false);

    // A <caster> or <target> buff test: the buff the actor must have, its stack count (0 for any) and hasBuffOwner,
    // and the buff it must not have with hasNotBuffOwner. An id of 0 is no buff.
    public readonly record struct BuffTest(int HasBuffId, int HasBuffCount, bool HasBuffOwner, int HasNotBuffId, bool HasNotBuffOwner);

    // An attack's uses, with the attack's point.
    public record AttackUses(string Point, Use[] Uses);

    // The level's own uses, and each attack's by motion index and the attack's place in the motion (the client keeps
    // them per <attack>, SkillAttackData::m_vAdditional).
    public record LevelUses(Use[] Level, IReadOnlyDictionary<(int Motion, int Attack), AttackUses> Attacks);

    private static readonly HashSet<string> ConditionFields = ["allowBattleRidingState", "onlyBattleRidingState", "probability", "useTargetCountFactor"];
    private static readonly HashSet<string> ActorConditions = ["caster", "target"];
    private static readonly HashSet<string> BuffTestFields = ["hasBuffCount", "hasBuffID", "hasBuffOwner", "hasNotBuffID", "hasNotBuffOwner"];

    // The skills and levels are the client's pick (PlayedClientSkills.SelectSkills).
    public static Dictionary<(int SkillId, short Level), LevelUses> Read(IEnumerable<XmlDocument> skillFiles, out int unsupported,
            Func<XmlElement, bool>? available = null, Func<XmlElement, XmlElement, XmlElement>? select = null) {
        unsupported = 0;
        var result = new Dictionary<(int, short), LevelUses>();
        foreach ((int id, (_, List<(short, XmlElement)> levels)) in PlayedClientSkills.SelectSkills(skillFiles, available, select)) {
            foreach ((short value, XmlElement level) in levels) {
                Use[] own = Uses(level, ref unsupported);
                var attacks = new Dictionary<(int, int), AttackUses>();
                int motionIndex = 0;
                foreach (XmlElement motion in Children(level, "motion")) {
                    int attackIndex = 0;
                    foreach (XmlElement attack in Children(motion, "attack")) {
                        Use[] uses = Uses(attack, ref unsupported);
                        if (uses.Length > 0) {
                            attacks[(motionIndex, attackIndex)] = new AttackUses(attack.GetAttribute("point"), uses);
                        }
                        attackIndex++;
                    }
                    motionIndex++;
                }
                if (own.Length > 0 || attacks.Count > 0) {
                    result[(id, value)] = new LevelUses(own, attacks);
                }
            }
        }
        return result;
    }

    // The level with the client's uses on its rows: on the level's own effects, and on the attack at the same place of the
    // same motion (on its on-damage effects for a dependOnDamageCount use), or, when the attack there has another point,
    // on the motion's first attack with the use's point. There a row takes the values of its use (WithUse), and a use
    // with no row is added, as the client keeps every <actionAdditional> of an <attack> or <level> as its own entry of
    // m_vAdditional (SkillAttackData::Load, SkillLevelData::Load): the same effect on two attacks, or twice on one with
    // another buff test, is two rows. A row pairs with the first use left of its effect id and level, else (once those
    // are paired) with the first left of its id. A level is taken and a use added only where the effect table holds it
    // (the client data also names effects that are in no effect file). Changed counts the rows that took other values,
    // unmatched the attack uses whose motion has no attack with their point.
    public static SkillMetadataLevel Merge(SkillMetadataLevel level, LevelUses uses, Func<int, short, bool> effectExists, out int added, out int changed, out int unmatched) {
        int extra = 0, taken = 0;
        SkillEffectMetadata[] Rows(SkillEffectMetadata[] rows, IEnumerable<Use> rowUses) {
            List<Use> left = rowUses.ToList();
            if (left.Count == 0) {
                return rows;
            }
            var result = (SkillEffectMetadata[]) rows.Clone();
            var paired = new bool[rows.Length];
            foreach (bool sameLevel in new[] { true, false }) {
                for (int i = 0; i < rows.Length; i++) {
                    if (paired[i] || rows[i] is not { Splash: null, Condition: not null, Skills: [var effect] }) {
                        continue;
                    }
                    int index = left.FindIndex(use => use.EffectId == effect.Id && (!sameLevel || use.Level == effect.Level));
                    if (index < 0) {
                        continue;
                    }
                    paired[i] = true;
                    result[i] = WithUse(rows[i], left[index], effectExists);
                    taken += ReferenceEquals(result[i], rows[i]) ? 0 : 1;
                    left.RemoveAt(index);
                }
            }
            SkillEffectMetadata[] missing = left.Where(use => effectExists(use.EffectId, use.Level)).Select(ToEffect).ToArray();
            extra += missing.Length;
            return missing.Length == 0 ? result : [.. result, .. missing];
        }

        Dictionary<(int, int), List<Use>> placed = Place(level, uses, out unmatched);
        SkillMetadataLevel merged = level with {
            Skills = Rows(level.Skills, uses.Level),
            Motions = level.Motions.Select((motion, motionIndex) => motion with {
                Attacks = motion.Attacks.Select((attack, attackIndex) => !placed.TryGetValue((motionIndex, attackIndex), out List<Use>? attackUses) ? attack
                    : attack with {
                        Skills = Rows(attack.Skills, attackUses.Where(use => !use.OnDamage)),
                        SkillsOnDamage = Rows(attack.SkillsOnDamage, attackUses.Where(use => use.OnDamage)),
                    }).ToArray(),
            }).ToArray(),
        };
        added = extra;
        changed = taken;
        return extra + taken == 0 ? level : merged;
    }

    // The row with what the client reads of its use (SkillActionAdditional::Load): the effect's level and linked skill,
    // whom it goes to, its stacks, and of its beginCondition the probability, useTargetCountFactor, the battle ride
    // flags and the caster's and target's buff tests. The rest of the condition, which the client does not read, stays
    // the data pack's. The same row where nothing differs.
    private static SkillEffectMetadata WithUse(SkillEffectMetadata row, Use use, Func<int, short, bool> effectExists) {
        SkillEffectMetadata.Skill effect = row.Skills[0];
        if (effect.Level != use.Level && effectExists(use.EffectId, use.Level)) {
            effect = effect with { Level = use.Level };
        }
        effect = effect with { LinkId = use.LinkSkillId };
        SkillEffectMetadataCondition pack = row.Condition!, client = ToEffect(use).Condition!;
        SkillEffectMetadataCondition condition = pack with {
            Owner = client.Owner,
            Target = client.Target,
            OverlapCount = client.OverlapCount,
            Condition = pack.Condition with {
                Probability = client.Condition.Probability,
                UseTargetCountFactor = client.Condition.UseTargetCountFactor,
                AllowOnBattleMount = client.Condition.AllowOnBattleMount,
                OnlyOnBattleMount = client.Condition.OnlyOnBattleMount,
                Caster = WithTest(pack.Condition.Caster, client.Condition.Caster),
                Target = WithTest(pack.Condition.Target, client.Condition.Target),
            },
        };
        return condition == pack && effect == row.Skills[0] ? row : row with { Skills = [effect], Condition = condition };
    }

    // The client's test, or the data pack's where the two test the same; the pack's buff level and count compare
    // (hasBuffLevel, hasBuffCountCompare), which the client does not read, stay on a test of the same buff.
    private static BeginConditionTarget? WithTest(BeginConditionTarget? pack, BeginConditionTarget? client) {
        static (int, int, bool, int, bool) Tested(BeginConditionTarget? test) {
            BeginConditionTarget.HasBuff? buff = test?.Buff.FirstOrDefault();
            return (buff?.Id ?? 0, buff?.Count ?? 0, buff?.Owned ?? false, test?.HasNotBuffIds.FirstOrDefault() ?? 0, test?.HasNotBuffOwned ?? false);
        }
        if (Tested(pack) == Tested(client)) {
            return pack;
        }
        return client is { Buff: [var tested] } && pack?.Buff.FirstOrDefault(buff => buff.Id == tested.Id) is { } same
            ? client with { Buff = [same with { Count = tested.Count, Owned = tested.Owned }] }
            : client;
    }

    // The pack attack each client attack's uses go to, in the client's attack order: the attack at the same place of the
    // same motion, or, when the attack there has another point, the motion's first attack with the use's point.
    // Unplaced counts the uses with no such attack.
    private static Dictionary<(int, int), List<Use>> Place(SkillMetadataLevel level, LevelUses uses, out int unplaced) {
        var placed = new Dictionary<(int, int), List<Use>>();
        unplaced = 0;
        foreach (((int motion, int attack), AttackUses attackUses) in uses.Attacks.OrderBy(entry => entry.Key)) {
            SkillMetadataAttack[] packAttacks = motion < level.Motions.Length ? level.Motions[motion].Attacks : [];
            int index = attack < packAttacks.Length && packAttacks[attack].Point == attackUses.Point
                ? attack
                : Array.FindIndex(packAttacks, other => other.Point == attackUses.Point);
            if (index < 0) {
                unplaced += attackUses.Uses.Length;
                continue;
            }
            if (!placed.TryGetValue((motion, index), out List<Use>? list)) {
                placed[(motion, index)] = list = [];
            }
            list.AddRange(attackUses.Uses);
        }
        return placed;
    }

    // The effect row the server applies for a use, as the ingest makes one of a conditionSkill (TriggerSkill.Convert).
    public static SkillEffectMetadata ToEffect(Use use) {
        var owner = System.Enum.IsDefined((SkillTargetType) use.Owner) && use.Owner > 0 ? (SkillTargetType) use.Owner : SkillTargetType.Owner;
        var condition = new BeginCondition(Level: 1, Mesos: 0, Gender: Gender.All, JobCode: [], Probability: use.Probability, CooldownTime: 0,
            DurationWithoutDamage: 0, DurationWithoutMoving: 0, OnlyShadowWorld: false, OnlyFlyableMap: false, AllowDead: false,
            AllowOnBattleMount: use.AllowOnBattleMount, OnlyOnBattleMount: use.OnlyOnBattleMount, AllowOnSurvival: false, DungeonGroupType: [],
            Stat: new Dictionary<BasicAttribute, long>(), Maps: [], MapTypes: [], Continents: [], ActiveSkill: [], Weapon: [],
            Target: Convert(use.TargetTest), Owner: null, Caster: Convert(use.CasterTest), UseTargetCountFactor: use.UseTargetCountFactor);
        return new SkillEffectMetadata(
            FireCount: 1,
            Skills: [new SkillEffectMetadata.Skill(use.EffectId, use.Level, use.LinkSkillId)],
            Condition: new SkillEffectMetadataCondition(condition, owner, (SkillTargetType) use.Target, use.OverlapCount, RandomCast: false),
            Splash: null);
    }

    // The test as the data pack's rows give it (MapperExtensions' SubConditionTarget convert): the buff at any level,
    // its stacks equal to the count when one is given, and the buff the actor must not have; none when the test is
    // empty (the client's HasContent: neither buff given), with hasNotBuffOwner as HasNotBuffOwned.
    private static BeginConditionTarget? Convert(BuffTest? test) {
        if (test is not { } value || (value.HasBuffId == 0 && value.HasNotBuffId == 0)) {
            return null;
        }
        return new BeginConditionTarget(
            Buff: value.HasBuffId != 0 ? [new BeginConditionTarget.HasBuff(value.HasBuffId, 0, value.HasBuffOwner, value.HasBuffCount, CompareType.Equals)] : [],
            Event: new BeginConditionTarget.EventCondition(EventConditionType.Activate, false, [], [], []),
            Stat: [], States: [], SubStates: [], Masteries: new Dictionary<MasteryType, int>(), NpcIds: [],
            HasNotBuffIds: value.HasNotBuffId != 0 ? [value.HasNotBuffId] : [],
            HasNotBuffOwned: value.HasNotBuffId != 0 && value.HasNotBuffOwner);
    }

    // The condition's fields are all ones read here, and its children only a <caster> and a <target> with only their
    // buff test's fields (a second <caster> or <target>, which the client does not read, is left out too).
    private static bool Supported(XmlElement condition) {
        if (condition.Attributes.OfType<XmlAttribute>().Any(attribute => !ConditionFields.Contains(attribute.Name))) {
            return false;
        }
        List<XmlElement> children = condition.ChildNodes.OfType<XmlElement>().ToList();
        return children.All(child => ActorConditions.Contains(child.Name)
                                     && !child.ChildNodes.OfType<XmlElement>().Any()
                                     && child.Attributes.OfType<XmlAttribute>().All(attribute => BuffTestFields.Contains(attribute.Name)))
               && children.GroupBy(child => child.Name).All(group => group.Count() == 1);
    }

    private static BuffTest? Test(XmlElement? condition, string name) {
        XmlElement? element = condition == null ? null : Children(condition, name).FirstOrDefault();
        if (element == null) {
            return null;
        }
        return new BuffTest(Number(element, "hasBuffID"), Number(element, "hasBuffCount"), Flag(element, "hasBuffOwner"),
            Number(element, "hasNotBuffID"), Flag(element, "hasNotBuffOwner"));
    }

    private static Use[] Uses(XmlElement parent, ref int unsupported) {
        var uses = new List<Use>();
        foreach (XmlElement row in Children(parent, "actionAdditional")) {
            int effectId = Number(row, "additionalID");
            if (effectId == 0) {
                continue;
            }
            XmlElement? condition = Children(row, "beginCondition").FirstOrDefault();
            if (condition != null && !Supported(condition)) {
                unsupported++;
                continue;
            }
            string link = row.GetAttribute("linkSkillID");
            uses.Add(new Use(
                EffectId: effectId,
                Level: (short) Number(row, "level", 1),
                Target: Number(row, "skillTarget"),
                Owner: Number(row, "skillOwner", 1),
                OnDamage: Flag(row, "dependOnDamageCount"),
                OverlapCount: Number(row, "overlapCount", 1),
                LinkSkillId: int.TryParse(link.Split(',')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int linkId) ? linkId : 0,
                AllowOnBattleMount: condition != null && Flag(condition, "allowBattleRidingState"),
                Probability: condition != null && float.TryParse(condition.GetAttribute("probability"), NumberStyles.Float, CultureInfo.InvariantCulture, out float rate) ? rate : 1f,
                OnlyOnBattleMount: condition != null && Flag(condition, "onlyBattleRidingState"),
                CasterTest: Test(condition, "caster"),
                TargetTest: Test(condition, "target"),
                UseTargetCountFactor: condition != null && Flag(condition, "useTargetCountFactor")));
        }
        return uses.ToArray();
    }

    private static IEnumerable<XmlElement> Children(XmlElement parent, string name) =>
        parent.ChildNodes.OfType<XmlElement>().Where(child => child.Name == name);

    // The client reads these flags with TiXmlElement::QueryBoolAttribute (XmlGetBool, SkillBeginCondition::Load): a
    // value starting with "true", "yes" or "1" in any case is set, any other value is not.
    private static bool Flag(XmlElement element, string attribute) => QueryBool(element.GetAttribute(attribute));

    public static bool QueryBool(string text) =>
        text.StartsWith("true", StringComparison.OrdinalIgnoreCase) || text.StartsWith("yes", StringComparison.OrdinalIgnoreCase)
        || text.StartsWith('1');

    private static int Number(XmlElement element, string attribute, int fallback = 0) {
        string text = element.GetAttribute(attribute);
        return text.Length > 0 && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : fallback;
    }
}
