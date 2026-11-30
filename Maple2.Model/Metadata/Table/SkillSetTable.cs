namespace Maple2.Model.Metadata;

// table/skillset.xml as CSkillSetTable::Load reads it (commonfiles/skillset.cpp:131-178): the rows the feature and
// locale filter keep (IsElementAvailable), each set's skills with their levels (skillIDs, skillLevels) and its learn
// skills (learnSkillIDs, learnSkillLevels). A later row of the same id replaces the earlier one (CAtlMap::SetAt). The
// slotLock, version and itemIDs columns only fill the quick slots, so they are not kept.
public record SkillSetTable(IReadOnlyDictionary<int, SkillSetTable.Entry> Entries) : Table {
    public static readonly SkillSetTable Empty = new(new Dictionary<int, Entry>());

    public record Entry(int Id, SkillLevel[] Skills, SkillLevel[] LearnSkills);

    public record SkillLevel(int Id, short Level);

    // CSkillSet::GetSkillLevel (skillset.cpp:75): the level of the set's first row of the skill, its skills before its
    // learn skills; 0 for a skill the set does not have and for a set the table does not have.
    public short Level(int setId, int skillId) {
        if (setId == 0 || !Entries.TryGetValue(setId, out Entry? entry)) {
            return 0;
        }
        foreach (SkillLevel skill in entry.Skills) {
            if (skill.Id == skillId) {
                return skill.Level;
            }
        }
        foreach (SkillLevel skill in entry.LearnSkills) {
            if (skill.Id == skillId) {
                return skill.Level;
            }
        }
        return 0;
    }
}
