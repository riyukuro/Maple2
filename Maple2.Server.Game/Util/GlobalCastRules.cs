using System.Diagnostics.CodeAnalysis;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Tools;

namespace Maple2.Server.Game.Util;

/// <summary>
/// The tests of a cast that only the global client (version 12) makes, or makes on another field than the KMS client:
/// CSkillSystem::CheckConditions (0x140c42c60) and CheckUse (0x140c3eaa0). The tests both clients share are in
/// SkillCastRules; SkillCastCheck asks these only in global mode.
/// </summary>
public static class GlobalCastRules {
    // The type a buff's or a field's skillUseDisable bit names: the sub type. The KMS client compares its main type.
    public static int DisabledType(SkillMetadataProperty property) => (int) property.SubType;

    // The home rows a cast is checked against. The KMS client asks one row, by main type; this one asks up to two: a
    // glide the air mount row, a climb the climb row, then any skill that has to be learned the skill row, unless it is
    // a climb, and last a potion (sub type 5) the potion row. So a glide that has to be learned meets both.
    public static IEnumerable<HomePermission> HomeRows(SkillMetadataProperty property) {
        if (property.State == ActorState.Glide) {
            yield return HomePermission.AirMount;
        }
        if (property.State == ActorState.Climb) {
            yield return HomePermission.Climb;
        } else if (!GlobalSkillKinds.NeedsNoLearning(property)) {
            yield return HomePermission.Skill;
        }
        if ((int) property.SubType == 5) {
            yield return HomePermission.Potion;
        }
    }

    // A glide that is not free is one the character has learned: from a skill book item for all but the one in a job's
    // tree, which SkillCastRules.TreeRefuses checks. JobSystemCli::vfunc_2 (0x14057cc50) passes no other, but for one the
    // current skill set gives. No item comes with such a glide, so nothing else would stop a client that has not learned it.
    public static bool GlideRefuses(bool laterMotion, bool inAnyTree, SkillMetadataProperty property, short? learnedLevel, short setLevel, short castLevel) =>
        !laterMotion && !inAnyTree && property.State == ActorState.Glide && !GlobalSkillKinds.NeedsNoLearning(property)
        && castLevel > Math.Max(learnedLevel ?? 0, setLevel);

    // The skill an effect places on the field. The global client takes the next lower level a skill has when it lacks the
    // one asked for (CSkill::Init, 0x140c346f0); a skill and an effect of its data ask for such a level.
    public static bool TryGetSkill(SkillMetadataStorage skills, int id, short level, [NotNullWhen(true)] out SkillMetadata? skill) =>
        TryGetSkill(ClientVersion.IsGms2, skills, id, level, out skill);

    internal static bool TryGetSkill(bool global, SkillMetadataStorage skills, int id, short level, [NotNullWhen(true)] out SkillMetadata? skill) {
        while (!skills.TryGet(id, level, out skill)) {
            if (!global || --level < 0) {
                return false;
            }
        }
        return true;
    }

    // The most objects a player's region attack hits, less what the effects held take off it (type 57, by value and by
    // rate; 0x140c34a70). The KMS client has no such effect.
    public static int TargetCount(int count, int value, float rate) => Math.Max(0, (int) ((float) ((long) count - value) - count * rate));

    // The begin condition of the level, which the KMS client leaves unread: the character's level, gender and job, the
    // mesos held, Maple Survival fields, trophies, items and stats. In the client's order, with the string id it shows.
    // The skill 20000011 is cast without the checks here too (SkillCastRules.UncheckedCastSkill), and only a cast's
    // first motion is checked. null: nothing refuses.
    public static int? NeedsRefusal(int skillId, bool laterMotion, BeginCondition condition, short level, Gender gender, JobCode job, long mesos,
            bool survivalField, Func<BeginConditionTrophy, bool> trophyReached, Func<BeginConditionItem, bool> itemHeld, Func<BasicAttribute, long> statHeld) {
        if (laterMotion || skillId == SkillCastRules.UncheckedCastSkill) {
            return null;
        }
        if (condition.Level > level) {
            return 0xe2;
        }
        if (condition.Gender != Gender.All && condition.Gender != gender) {
            return 0x2d;
        }
        if (condition.JobCode.Length > 0 && !condition.JobCode.Contains(job)) {
            return 0x2f;
        }
        if (condition.Mesos > mesos) {
            return 0x34;
        }
        if (survivalField && !condition.AllowOnSurvival) {
            return 0x52;
        }
        if (condition.NeedTrophies?.Any(trophy => !trophyReached(trophy)) == true) {
            return 0x59;
        }
        if (condition.NeedItems?.Any(item => !itemHeld(item)) == true) {
            return 0;
        }
        foreach ((BasicAttribute attribute, long need) in condition.Stat) {
            // Spirit is tested with the cost reductions, for both clients (SkillCastCheck.HandsAndSpiritAllow).
            if (attribute != BasicAttribute.Spirit && need > 0 && need > statHeld(attribute)) {
                return 0x30;
            }
        }
        return null;
    }
}
