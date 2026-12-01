namespace Maple2.Model.Game;

public class SkillBook {
    public int MaxSkillTabs;
    public long ActiveSkillTabId;

    public List<SkillTab> SkillTabs;
    // The skills learned from a skill book item (Job 7), outside the job tree: skill id to level.
    public Dictionary<int, short> ExtraSkills;

    public SkillBook() {
        MaxSkillTabs = 1;
        ActiveSkillTabId = 0;
        SkillTabs = [];
        ExtraSkills = [];
    }
}
