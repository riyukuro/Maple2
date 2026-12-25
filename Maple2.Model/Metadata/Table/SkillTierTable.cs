namespace Maple2.Model.Metadata;

// table/itemoptionskilltier.xml as the client reads it (LoadItemOptionSkillTier, skilltieroptionmanager.cpp:154): the
// skills each skill level tier raises, one or more of every job. The special abilities 77 to 90 (skill_levelup_tier_1 to
// 14, IsSkillLevelUpTier, specialability.cpp:385) are the tiers 1 to 14 (GetSkillTier, :410).
public record SkillTierTable(IReadOnlyDictionary<int, int[]> Tiers) : Table {
    public const int Count = 14;
    public static readonly SkillTierTable Empty = new(new Dictionary<int, int[]>());

    // The levels the tiers give a skill, tierLevels[i] being the total of tier i + 1. The client keeps one level per
    // skill (CSkillTierOptionManager::Update, skilltieroptionmanager.cpp:101): two tiers with the same skill (KR: Rune
    // Blade 10900061 in tiers 2 and 4) do not add up, the tier changed last writes it. The highest is taken here, so
    // no level the client can show is refused.
    public int Bonus(int skillId, IReadOnlyList<int> tierLevels) {
        int bonus = 0;
        for (int i = 0; i < tierLevels.Count; i++) {
            if (tierLevels[i] > bonus && Tiers.TryGetValue(i + 1, out int[]? skills) && Array.IndexOf(skills, skillId) >= 0) {
                bonus = tierLevels[i];
            }
        }
        return bonus;
    }

    // JobSystem::vfunc_1 (guess/jobsystem.cpp:193): the learned level, 0 for an unlearned skill, and the bonus, up to
    // the skill's highest level.
    public static short Level(short learned, int bonus, short maxLevel) =>
        bonus <= 0 ? learned : (short) Math.Max(learned, Math.Min(maxLevel, learned + bonus));
}
