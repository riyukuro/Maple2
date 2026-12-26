using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.Util;
using Maple2.Tools;
using Maple2.Tools.Extensions;
using Serilog;

namespace Maple2.Server.Game.Manager.Config;

public class SkillInfo : IByteSerializable {
    public const int SKILL_TYPES = 4;
    public const int SKILL_RANKS = 2;

    private readonly JobTable jobTable;
    private readonly SkillMetadataStorage skillMetadata;

    public Job Job { get; private set; }
    public readonly IDictionary<int, Skill>[,] Skills;
    public readonly IDictionary<int, Skill>[,] SubSkills;
    // Every skill of every job's tree, main and sub.
    private readonly HashSet<int> treeSkills;
    // The own tree's skills: a main skill to itself, a sub skill to its main skill.
    private Dictionary<int, int> mainOf = new();
    // The job table's sub skills that have no skill file, warned of once per process, not at each login: the KR job.xml
    // rows JobChange_01/02 list 10700082 under Haste (10700081), and only an additional effect has that id.
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> MissingSubSkills = new();
    // The skills learned from skill book items (Job 7), outside the job tree, in the order learned. The client keeps
    // them in its book as extra skills (JobSystem::vfunc_3, guess/jobsystem.cpp:224; JobSkill::Init lets an extra
    // skill in that is in no tree, :44).
    private readonly Dictionary<int, Skill> extraSkills = new();

    public SkillInfo(JobTable jobTable, SkillMetadataStorage skillMetadata, Job job, SkillTab? skillTab) {
        this.jobTable = jobTable;
        this.skillMetadata = skillMetadata;

        Skills = new IDictionary<int, Skill>[SKILL_TYPES, SKILL_RANKS];
        SubSkills = new IDictionary<int, Skill>[SKILL_TYPES, SKILL_RANKS];
        for (int i = 0; i < SKILL_TYPES; i++) {
            for (int j = 0; j < SKILL_RANKS; j++) {
                Skills[i, j] = new Dictionary<int, Skill>();
                SubSkills[i, j] = new Dictionary<int, Skill>();
            }
        }

        treeSkills = SkillCastRules.TreeSkills(jobTable);

        SetJob(job);
        SetTab(skillTab);

        // Disable all notifications when loading.
        foreach (IDictionary<int, Skill> dict in Skills) {
            foreach (Skill skill in dict.Values) {
                skill.Notify = false;
            }
        }
    }

    public void SetJob(Job job) {
        // If job is unchanged, we do not need to update Skills.
        if (Job == job) {
            return;
        }

        if (!jobTable.Entries.TryGetValue(job.Code(), out JobTable.Entry? jobTableEntry)) {
            throw new ArgumentException($"No Table found for job: {job} => {job.Code()}");
        }

        foreach (IDictionary<int, Skill> dict in Skills) {
            dict.Clear();
        }
        foreach (IDictionary<int, Skill> dict in SubSkills) {
            dict.Clear();
        }
        mainOf = SkillCastRules.MainSkills(jobTableEntry, job.IsAwakening());

        var baseSkills = new HashSet<int>(jobTableEntry.BaseSkills);
        foreach ((SkillRank rank, JobTable.Skill[] jobSkills) in jobTableEntry.Skills) {
            if (rank is not (SkillRank.Basic or SkillRank.Awakening)) {
                Log.Warning("Skipping the skills of job {Job} at rank {Rank}", job, rank);
                continue;
            }
            if (rank == SkillRank.Awakening && !job.IsAwakening()) {
                continue;
            }

            foreach (JobTable.Skill skillData in jobSkills) {
                short baseLevel = (short) (baseSkills.Contains(skillData.Main) ? 1 : 0);
                var subSkills = new List<Skill>(skillData.Sub.Length);
                foreach (int subSkillId in skillData.Sub) {
                    if (!skillMetadata.TryGet(subSkillId, 1, out SkillMetadata? subMetadata)) {
                        if (MissingSubSkills.TryAdd(subSkillId, 0)) {
                            Log.Warning("Skipping invalid subSkillId:{SkillId}", subSkillId);
                        }
                        continue;
                    }

                    var subSkill = new Skill(subSkillId, baseLevel, subMetadata.Property.MaxLevel);
                    subSkills.Add(subSkill);
                    SubSkills[(int) subMetadata.Property.Type, (int) rank].Add(subSkillId, subSkill);
                }

                if (!skillMetadata.TryGet(skillData.Main, 1, out SkillMetadata? metadata)) {
                    throw new InvalidOperationException($"Nonexistent skillId:{skillData.Main}");
                }

                var skill = new Skill(skillData.Main, subSkills.ToArray(), baseLevel, metadata.Property.MaxLevel);
                Skills[(int) metadata.Property.Type, (int) rank].Add(skill.Id, skill);
                Log.Verbose("+Skill[{Type}, {Rank}] = {Id} ({Name})", metadata.Property.Type, rank, skill.Id, metadata.Name);
            }
        }

        Job = job;
    }

    public void SetTab(SkillTab? skillTab) {
        var skillMap = new Dictionary<int, (int, int)>();
        if (skillTab != null) {
            foreach ((int skillId, int points) in skillTab.Skills) {
                skillMap[skillId] = (skillId, points);
            }
        }

        foreach (IDictionary<int, Skill> dict in Skills) {
            foreach (Skill skill in dict.Values) {
                if (skillMap.TryGetValue(skill.Id, out (int SkillId, int Points) tabSkill)) {
                    skill.SetLevel((short) (skill.BaseLevel + tabSkill.Points));
                } else {
                    skill.Reset();
                }
            }
        }
    }

    /// <summary>
    /// Returns <b>Main</b> skills with specified filtering.
    /// </summary>
    /// <param name="type">Type of main skills to return.</param>
    /// <param name="rank">Rank of main skills to return.</param>
    /// <returns>Enumerable of skills that match the filter.</returns>
    public IEnumerable<Skill> GetMainSkills(SkillType type, SkillRank rank) {
        if (rank is SkillRank.Basic or SkillRank.Both) {
            foreach (Skill skill in Skills[(int) type, (int) SkillRank.Basic].Values) {
                yield return skill;
            }
        }

        if (rank is SkillRank.Awakening or SkillRank.Both) {
            foreach (Skill skill in Skills[(int) type, (int) SkillRank.Awakening].Values) {
                yield return skill;
            }
        }
    }

    /// <summary>
    /// Returns <b>Main</b> job-specific skills with specified filtering.
    /// </summary>
    /// <param name="type">Type of main skills to return.</param>
    /// <param name="rank">Rank of main skills to return.</param>
    /// <returns>Enumerable of skills that match the filter.</returns>
    public SortedDictionary<int, Skill> GetMainLearnedJobSkills(SkillType type, SkillRank rank) {
        return new SortedDictionary<int, Skill>(GetMainSkills(type, rank)
            .Where(skill => skill is { Level: > 0, Id: < 20000000 })
            .ToDictionary(skill => skill.Id, skill => skill));
    }

    /// <summary>
    /// Returns <b>Main</b> and <b>Sub</b> skills with specified filtering.
    /// </summary>
    /// <param name="type">Type of skills to return.</param>
    /// <param name="rank">Rank of skills to return.</param>
    /// <returns>Enumerable of skills that match the filter.</returns>
    public IEnumerable<Skill> GetSkills(SkillType type, SkillRank rank) {
        if (rank is SkillRank.Basic or SkillRank.Both) {
            foreach (Skill skill in Skills[(int) type, (int) SkillRank.Basic].Values) {
                yield return skill;
            }
            foreach (Skill skill in SubSkills[(int) type, (int) SkillRank.Basic].Values) {
                yield return skill;
            }
        }

        if (rank is SkillRank.Awakening or SkillRank.Both) {
            foreach (Skill skill in Skills[(int) type, (int) SkillRank.Awakening].Values) {
                yield return skill;
            }
            foreach (Skill skill in SubSkills[(int) type, (int) SkillRank.Awakening].Values) {
                yield return skill;
            }
        }
    }

    public Skill? GetMainSkill(int skillId, SkillRank rank = SkillRank.Both) {
        for (int i = 0; i < SKILL_TYPES; i++) {
            if (rank is SkillRank.Basic or SkillRank.Both) {
                if (Skills[i, (int) SkillRank.Basic].TryGetValue(skillId, out Skill? skill)) {
                    return skill;
                }
            }

            if (rank is SkillRank.Awakening or SkillRank.Both) {
                if (Skills[i, (int) SkillRank.Awakening].TryGetValue(skillId, out Skill? skill)) {
                    return skill;
                }
            }
        }

        return null;
    }

    // A skill learned from a skill book item; false when the skill is already held. Not checked here: the item.
    public bool AddExtraSkill(int skillId, short level, bool notify) {
        if (extraSkills.ContainsKey(skillId) || mainOf.ContainsKey(skillId) || !skillMetadata.TryGet(skillId, level, out SkillMetadata? metadata)) {
            return false;
        }
        extraSkills[skillId] = new Skill(skillId, level, Math.Max(metadata.Property.MaxLevel, level), extra: true) { Notify = notify };
        return true;
    }

    public bool HasExtraSkill(int skillId) => extraSkills.ContainsKey(skillId);

    // The level a skill book taught the skill at, null when none did.
    public short? ExtraSkillLevel(int skillId) => extraSkills.TryGetValue(skillId, out Skill? skill) ? skill.Level : null;

    // The extra skills written in the book: one the own tree holds as well (after a job change) is written once,
    // as the tree's; the count is one byte (JobSystem::vfunc_7, guess/jobsystem.cpp:281). A book made without its
    // constructor (the field entry and FieldAddUser layout tests build one so) has none.
    private IEnumerable<Skill> WrittenExtraSkills(int treeCount) =>
        (extraSkills?.Values ?? Enumerable.Empty<Skill>()).Where(skill => !mainOf.ContainsKey(skill.Id)).Take(Math.Max(0, byte.MaxValue - treeCount));

    // Whether the skill is in any job's skill tree.
    public bool InAnyTree(int skillId) => treeSkills.Contains(skillId);

    // The level the own tree holds the skill at (a sub skill: its main skill's level); null when not in it.
    public short? TreeLevel(int skillId) => mainOf.TryGetValue(skillId, out int main) ? GetMainSkill(main)?.Level : null;

    // The main skill of an own tree's skill (itself for a main skill), 0 when the own tree lacks it.
    public int MainOf(int skillId) => mainOf.GetValueOrDefault(skillId);

    // The highest level of an own tree's skill, main or sub, by its own data.
    public short MaxLevel(int skillId) {
        foreach (IDictionary<int, Skill>[,] ranks in new[] { Skills, SubSkills }) {
            foreach (IDictionary<int, Skill> skills in ranks) {
                if (skills.TryGetValue(skillId, out Skill? skill)) {
                    return skill.MaxLevel;
                }
            }
        }
        return 0;
    }

    // The global client's record (JobSystem::vfunc_7 there): the job itself in place of the rank, then the classes, here
    // always one: its job group and a list for each of the four skill types, with both ranks' skills together.
    private void WriteGms2(IByteWriter writer) {
        writer.WriteInt((int) Job);
        writer.WriteByte(1);
        writer.WriteInt((int) Job.Code());
        List<Skill>[] lists = new List<Skill>[SKILL_TYPES];
        for (int i = 0; i < SKILL_TYPES; i++) {
            lists[i] = [];
            for (int j = 0; j < SKILL_RANKS; j++) {
                lists[i].AddRange(Skills[i, j].Values);
                lists[i].AddRange(SubSkills[i, j].Values);
            }
        }
        foreach (Skill extra in WrittenExtraSkills(0)) {
            int type = skillMetadata.TryGet(extra.Id, 1, out SkillMetadata? metadata) ? (int) metadata.Property.Type : 0;
            lists[type].Add(extra);
        }
        foreach (List<Skill> list in lists) {
            int count = Math.Min(list.Count, byte.MaxValue);
            writer.WriteByte((byte) count);
            foreach (Skill skill in list.Take(count)) {
                writer.WriteClass<Skill>(skill);
            }
        }
    }

    public void WriteTo(IByteWriter writer) {
        if (ClientVersion.IsGms2) {
            WriteGms2(writer);
            return;
        }
        // JobSystem's rank, which decides which skills the client shows as learned (rank >= the skill's
        // job level). The client computes it as JobTable::GetJobRank: the last digit of the job + 1,
        // so 1 for a first job and 2 after the awakening.
        writer.WriteInt((int) Job % 10 + 1);
        writer.WriteInt((int) Job.Code());
        int count = 0;
        for (int i = 0; i < SKILL_TYPES; i++) {
            for (int j = 0; j < SKILL_RANKS; j++) {
                count += Skills[i, j].Count + SubSkills[i, j].Count;
            }
        }
        List<Skill> extras = WrittenExtraSkills(count).ToList();
        writer.WriteByte((byte) (count + extras.Count));
        for (int i = 0; i < SKILL_TYPES; i++) {
            for (int j = 0; j < SKILL_RANKS; j++) {
                foreach (Skill skill in Skills[i, j].Values) {
                    writer.WriteClass<Skill>(skill);
                }
                foreach (Skill subSkill in SubSkills[i, j].Values) {
                    writer.WriteClass<Skill>(subSkill);
                }
            }
        }
        foreach (Skill extra in extras) {
            writer.WriteClass<Skill>(extra);
        }
    }

    public class Skill : IByteSerializable {
        public readonly int Id;
        public readonly short BaseLevel;
        public readonly short MaxLevel;
        public short Level { get; private set; }
        public bool Notify;
        // Learned from a skill book item, not from the tree.
        public readonly bool Extra;

        private readonly Skill[] subSkills;

        public Skill(int id, Skill[] subSkills, short baseLevel, short maxLevel, bool extra = false) {
            Id = id;
            this.subSkills = subSkills;
            BaseLevel = baseLevel;
            MaxLevel = maxLevel;
            Level = baseLevel;
            Extra = extra;
        }

        public Skill(int id, short baseLevel, short maxLevel, bool extra = false) : this(id, [], baseLevel, maxLevel, extra) { }

        public void Reset() {
            Level = BaseLevel;
            Notify = false;
        }

        public void SetLevel(short level, bool notify = true) {
            if (notify && BaseLevel == 0 && Level == 0 && level > 0) {
                Notify = notify;
            }

            Level = Math.Clamp(level, BaseLevel, MaxLevel);
            foreach (Skill subSkill in subSkills) {
                subSkill.SetLevel(level, false);
            }
        }

        // JobSkill::Read (jobsystem.cpp:129): the level, then changed, learned and extra. Changed is the skill learned
        // just now: the client's "learned skill" reward notice and the tree's newSkill mark. Extra is a skill granted
        // outside the job tree, which the skill tree leaves out (UISkillBookTreeDialog::RefreshAll): a skill learned
        // from a skill book item.
        // The global client has changed and learned in front of the id.
        public void WriteTo(IByteWriter writer) {
            if (ClientVersion.IsGms2) {
                writer.WriteBool(Notify);
                writer.WriteBool(Level > 0);
                writer.WriteInt(Id);
                writer.WriteInt(Math.Max((int) Level, 1));
                writer.WriteBool(Extra);

                Notify = false;
                return;
            }
            writer.WriteInt(Id);
            writer.WriteInt(Math.Max((int) Level, 1));
            writer.WriteBool(Notify);
            writer.WriteBool(Level > 0);
            writer.WriteBool(Extra);

            Notify = false;
        }
    }
}
