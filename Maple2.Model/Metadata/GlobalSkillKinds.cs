using Maple2.Model.Enum;

namespace Maple2.Model.Metadata;

/// <summary>
/// The global client keeps a skill's type, sub type, state and emotion type apart (skill::Kinds), where the KMS client
/// folds them into one main type. The server's rules are written for the main type, so a global skill gets the one
/// the KMS data gives the same skill: read off the 9,166 skills both packs have. KMS main types the global fields have no
/// combination for (30 and 31) stay 0 here, and skill 10100061 is an active skill of sub type 2 there, a passive one in KMS.
/// The rules where the two clients differ read the global fields themselves (GlobalCastRules).
/// </summary>
public static class GlobalSkillKinds {
    public static int MainType(SkillType type, int subType, ActorState state, string emotion, int emotionType) {
        if (HasEmotion(emotion, emotionType)) {
            return emotionType == 1 ? 14 : 15;
        }
        return type switch {
            SkillType.Passive => 6,
            SkillType.Consumable => (subType, state) switch {
                (_, ActorState.Summon) => 10,
                (_, ActorState.Glide) => 7,
                (5, _) => 5,
                (8, _) => 17,
                (9, _) => 18,
                _ => 3,
            },
            // A glide that is not free has to be learned, which main type 7 has not: it stays 0, and its state is the data's.
            SkillType.Active => (subType, state) switch {
                (_, ActorState.Glide) => 0,
                (_, ActorState.Climb) => 13,
                (_, ActorState.Hold) => 12,
                (_, ActorState.SwimDash) => 11,
                (1 or 2 or 4, _) => subType,
                _ => 0,
            },
            _ => 0,
        };
    }

    // skill::Kinds::HasEmotion (0x14045d510).
    public static bool HasEmotion(string emotion, int emotionType) => emotionType is 1 or 2 && !string.IsNullOrEmpty(emotion);

    // JobSystemCli::vfunc_2 (0x14057cc50) passes these without looking for them in the job's skills: a free skill
    // (skill::Kinds::IsFree, type 3) and an emotion. In KMS thirteen main types pass.
    public static bool NeedsNoLearning(SkillType type, bool emotion) => type == SkillType.Consumable || emotion;

    // The same on ingested metadata, whose main type 14 and 15 are the emotions.
    public static bool NeedsNoLearning(SkillMetadataProperty property) => NeedsNoLearning(property.Type, property.MainType is 14 or 15);
}
