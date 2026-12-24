using Maple2.Model.Metadata;
using static Maple2.Model.Metadata.AiMetadata;

namespace Maple2.Server.Game.Util;

/// <summary>
/// The skillRange conditions of a battle tree that ask for a skill the npc does not have. The AI files are written for
/// the server's skill lists, and the GMS2 client's npc data often has a shorter one (one skill where the file goes up to
/// the third). Such a condition never passes, which is right for a branch that would cast the missing skill. Where it
/// also stands around the casts of the skills the npc has, the npc only ever stands: 21499190 and 21400189 have one
/// skill, and their file first asks whether the target is in the reach of the third.
/// </summary>
public static class AiMissingSkills {
    /// <summary>
    /// A cast of a skill the npc has. WalksUp: the branch looks after the distance itself, with a skillRange of a skill
    /// the npc has above the cast and a trace to one.
    /// </summary>
    public readonly record struct Cast(int Idx, bool WalksUp);

    /// <summary>
    /// Whether the battle tree has casts of the npc's skills and each of them stands behind the reach of a missing one.
    /// </summary>
    public static bool CloseEveryCast(AiMetadata ai, Func<int, bool> hasSkill) {
        return Casts(ai.Battle, throughMissing: true) && !Casts(ai.Battle, throughMissing: false);

        bool Casts(IEnumerable<Entry> entries, bool throughMissing, int depth = 0) => entries.Any(entry => entry switch {
            SkillNode node when hasSkill(node.Idx) => true,
            SkillRangeCondition condition when !throughMissing && !hasSkill(condition.SkillIdx) => false,
            _ => Below(ai, entry, depth) is { } below && Casts(below.Entries, throughMissing, below.Depth),
        });
    }

    /// <summary>The first cast of a skill the npc has under the condition, null when there is none.</summary>
    public static Cast? FirstCastBehind(AiMetadata ai, SkillRangeCondition condition, Func<int, bool> hasSkill) {
        return First(condition.Entries, false) is { } cast ? cast with { WalksUp = cast.WalksUp && Traces(condition.Entries) } : null;

        Cast? First(IEnumerable<Entry> entries, bool ranged, int depth = 0) {
            foreach (Entry entry in entries) {
                if (entry is SkillNode skill && hasSkill(skill.Idx)) {
                    return new Cast(skill.Idx, ranged);
                }
                bool inRange = ranged || entry is SkillRangeCondition own && hasSkill(own.SkillIdx);
                if (Below(ai, entry, depth) is { } below && First(below.Entries, inRange, below.Depth) is { } found) {
                    return found;
                }
            }
            return null;
        }

        bool Traces(IEnumerable<Entry> entries, int depth = 0) => entries.Any(entry =>
            entry is TraceNode trace && hasSkill(trace.SkillIdx) || Below(ai, entry, depth) is { } below && Traces(below.Entries, below.Depth));
    }

    // What stands under an entry: a node's entries, with the conditions of a conditions node, and those of the preset an
    // entry names. A preset may name another one; the depth ends one that names itself.
    private static (IEnumerable<Entry> Entries, int Depth)? Below(AiMetadata ai, Entry entry, int depth) => entry switch {
        ConditionsNode node => (node.Conditions.Concat(node.Entries), depth),
        Node node => (node.Entries, depth),
        AiPreset preset when depth < 8 && ai.AiPresets.FirstOrDefault(value => value.Name == preset.Name) is { } definition => (definition.Entries, depth + 1),
        _ => null,
    };
}
