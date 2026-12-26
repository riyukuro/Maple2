using System.Xml;
using Maple2.File.Ingest.Mapper;

namespace Maple2.File.Ingest.Utils;

/// <summary>
/// The skills a player's client can send in a cast, by the client's rule. Every cast record the client sends
/// comes from CSkillSystem::CreateSkillRecord (client/ms2/skillslot.cpp:2140) or from the quick slot path before
/// it (FUN_141764e30, :2084), and the skill must pass JobSystemCli::vfunc_2 (client/ms2/jobsystemcli.cpp:80):
/// a skill of a main type that needs no learning (SkillData::FUN_1407e9f30, commonfiles/skilloverlapcompare.cpp:1111)
/// passes; any other must be in the skill set the player holds (a ride's, a transformation effect's skillSetID),
/// in the skill tree, a lapenshard's skill (the equipped item's skill id, MyPC mypc.cpp:4311) or the sub skill of
/// a tree skill. The other senders are item skills (inventory, the bound item box, the pet's item), the constants
/// the client casts by id (hold attack, pet summon, return home, one shot) and the skills a cast turns into: the
/// combo's output skill, the change skill, the jump (kinds jump, GetCastSkillId) and the default skill of
/// stateAttr useDefaultSkillID. Emotions (main types 14 and 15) need no learning. A skill none of these reach is
/// cast only by the server (condition skills, effect event and splash skills, NPC and boss skills).
/// </summary>
public static class PlayerSkillSources {
    // SkillData::FUN_1407e9f30 returns false for these main types: the skill needs no learning.
    // Main type 12 (hold, 20000031) is not among them and only its own jump reaches it, so it is NoPlayerSource and a
    // state skill 0x21 of it is refused. That is the client's rule too: it enters a hold directly (HoldAction::vfunc_2,
    // actionkeyobject.cpp:2273; StateSkill::FUN_1417f0070, stateskill.cpp:2815), never through UseStateSkill.
    public static readonly HashSet<int> NoLearnMainTypes = [1, 3, 4, 5, 7, 10, 11, 13, 14, 15, 17, 18, 19];

    // The constants.xml keys whose value is a skill the client casts by id.
    public static readonly string[] SkillConstants = ["HoldAttackSkillID", "SummonPetSkillID", "returnHomeSkill", "returnHomeSkillMerat", "OneShotSkillID"];

    /// <summary>
    /// The main and sub skills of every job of a job.xml: the data pack's &lt;skill main=".." sub=".."/&gt; and the
    /// played client's &lt;skills&gt;&lt;v skillID=".." subSkillIDs=".."/&gt;, the row JobSkillData::Load reads
    /// (commonfiles/jobtable.cpp:99).
    /// </summary>
    public static IEnumerable<int> TreeSkills(XmlDocument job) {
        foreach ((string path, string main, string sub) in new[] { ("//skill", "main", "sub"), ("//skills/v", "skillID", "subSkillIDs") }) {
            XmlNodeList? nodes = job.SelectNodes(path);
            if (nodes == null) {
                continue;
            }
            foreach (XmlElement skill in nodes.OfType<XmlElement>()) {
                foreach (int id in Ids(skill.GetAttribute(main)).Concat(Ids(skill.GetAttribute(sub)))) {
                    yield return id;
                }
            }
        }
    }

    /// <summary>The normal attack of every weapon action of a weaponaction.xml (&lt;weapon normalAttack=".."/&gt;).</summary>
    public static IEnumerable<int> NormalAttacks(XmlDocument weaponAction) =>
        TableMapper.ReadWeaponAction(weaponAction).Actions.Select(action => action.NormalAttack).Where(id => id != 0);

    /// <summary>The skills of every skill set of a skillset.xml (&lt;skillSet skillIDs="a, b"/&gt;).</summary>
    public static IEnumerable<int> SkillSetSkills(XmlDocument skillSet) {
        XmlNodeList? nodes = skillSet.SelectNodes("//skillSet");
        if (nodes == null) {
            yield break;
        }
        foreach (XmlElement set in nodes.OfType<XmlElement>()) {
            foreach (int id in Ids(set.GetAttribute("skillIDs"))) {
                yield return id;
            }
        }
    }

    /// <summary>Each skill set of a skillset.xml with its skills (skillIDs).</summary>
    public static IEnumerable<(int Id, int[] Skills)> SkillSets(XmlDocument skillSet) {
        XmlNodeList? nodes = skillSet.SelectNodes("//skillSet");
        if (nodes == null) {
            yield break;
        }
        foreach (XmlElement set in nodes.OfType<XmlElement>()) {
            if (int.TryParse(set.GetAttribute("id"), out int id) && id != 0) {
                yield return (id, Ids(set.GetAttribute("skillIDs")).ToArray());
            }
        }
    }

    /// <summary>The skill sets a riding file's mounts give (&lt;basic skillSetID=".."/&gt;), whatever their feature or locale.</summary>
    public static IEnumerable<int> RideSkillSets(XmlDocument riding) {
        XmlNodeList? nodes = riding.SelectNodes("//basic");
        if (nodes == null) {
            yield break;
        }
        foreach (XmlElement basic in nodes.OfType<XmlElement>()) {
            if (int.TryParse(basic.GetAttribute("skillSetID"), out int id) && id != 0) {
                yield return id;
            }
        }
    }

    /// <summary>The skill sets an additional effect file's levels give (skillSetID, any element).</summary>
    public static IEnumerable<int> EffectSkillSets(XmlDocument effect) {
        XmlNodeList? nodes = effect.SelectNodes("//*[@skillSetID]");
        if (nodes == null) {
            yield break;
        }
        foreach (XmlElement node in nodes.OfType<XmlElement>()) {
            if (int.TryParse(node.GetAttribute("skillSetID"), out int id) && id != 0) {
                yield return id;
            }
        }
    }

    /// <summary>
    /// The skills only a mount's skill set lets the client cast, each with the sets that do. The client adds the
    /// set of the ridee it gets on (MyPC::vfunc_120, mypc.cpp:3299) and removes it on the ride-off (vfunc_121, :3351);
    /// JobSystemCli::vfunc_2 passes a skill that needs learning only while a held set has it. A ride set is one no
    /// additional effect gives (a set the effects give too is held without a ride). A skill castable without the ride
    /// sets (baseGranted: trees, the other sets, items, constants, and what their casts turn into) is not listed;
    /// one a ride set's cast turns into is listed with that set.
    /// </summary>
    public static Dictionary<int, int[]> RideOnlySkills(IReadOnlyDictionary<int, int> mainTypes, IReadOnlyDictionary<int, HashSet<int>> edges,
            IEnumerable<int> baseGranted, IReadOnlyDictionary<int, int[]> rideSets) => RideOnlySkills(NoLearnSkills(mainTypes), edges, baseGranted, rideSets);

    public static Dictionary<int, int[]> RideOnlySkills(IReadOnlySet<int> free, IReadOnlyDictionary<int, HashSet<int>> edges,
            IEnumerable<int> baseGranted, IReadOnlyDictionary<int, int[]> rideSets) {
        HashSet<int> granted = baseGranted.ToHashSet();
        HashSet<int> castable = Castable(free, edges, granted);
        var sets = new Dictionary<int, SortedSet<int>>();
        foreach ((int setId, int[] skills) in rideSets) {
            foreach (int id in Castable(free, edges, granted.Concat(skills))) {
                if (castable.Contains(id)) {
                    continue;
                }
                if (!sets.TryGetValue(id, out SortedSet<int>? held)) {
                    sets[id] = held = [];
                }
                held.Add(setId);
            }
        }
        return sets.ToDictionary(entry => entry.Key, entry => entry.Value.ToArray());
    }

    /// <summary>The values of the skill constants of a constants.xml, whatever their feature or locale.</summary>
    public static IEnumerable<int> ConstantSkills(XmlDocument constants) {
        XmlNodeList? nodes = constants.SelectNodes("//v");
        if (nodes == null) {
            yield break;
        }
        foreach (XmlElement v in nodes.OfType<XmlElement>()) {
            if (SkillConstants.Contains(v.GetAttribute("key")) && int.TryParse(v.GetAttribute("value"), out int id) && id != 0) {
                yield return id;
            }
        }
    }

    /// <summary>The skills a cast of a played client's skill element turns into, any level.</summary>
    public static IEnumerable<int> Edges(XmlElement skill) {
        foreach ((string element, string attribute) in new[] { ("combo", "outputSkill"), ("changeSkill", "changeSkillID"), ("stateAttr", "useDefaultSkillID"), ("kinds", "jump") }) {
            XmlNodeList? nodes = skill.SelectNodes($".//{element}");
            if (nodes == null) {
                continue;
            }
            foreach (XmlElement node in nodes.OfType<XmlElement>()) {
                foreach (int id in Ids(node.GetAttribute(attribute))) {
                    yield return id;
                }
            }
        }
    }

    /// <summary>
    /// The skills a player can cast: those of a main type that needs no learning, the granted ones, and every skill
    /// one of them turns into.
    /// </summary>
    public static HashSet<int> Castable(IReadOnlyDictionary<int, int> mainTypes, IReadOnlyDictionary<int, HashSet<int>> edges, IEnumerable<int> granted) =>
        Castable(NoLearnSkills(mainTypes), edges, granted);

    /// <summary>The skills of a main type that needs no learning.</summary>
    public static HashSet<int> NoLearnSkills(IReadOnlyDictionary<int, int> mainTypes) =>
        mainTypes.Where(entry => NoLearnMainTypes.Contains(entry.Value)).Select(entry => entry.Key).ToHashSet();

    /// <summary>The same with the skills that need no learning given (the global data tells them by other fields, GlobalSkillKinds).</summary>
    public static HashSet<int> Castable(IReadOnlySet<int> free, IReadOnlyDictionary<int, HashSet<int>> edges, IEnumerable<int> granted) {
        var castable = new HashSet<int>();
        var todo = new Stack<int>();
        foreach (int id in free.Concat(granted)) {
            if (castable.Add(id)) {
                todo.Push(id);
            }
        }
        while (todo.Count > 0) {
            if (!edges.TryGetValue(todo.Pop(), out HashSet<int>? next)) {
                continue;
            }
            foreach (int id in next) {
                if (castable.Add(id)) {
                    todo.Push(id);
                }
            }
        }
        return castable;
    }

    private static IEnumerable<int> Ids(string value) {
        if (string.IsNullOrEmpty(value)) {
            yield break;
        }
        foreach (string part in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) {
            if (int.TryParse(part, out int id) && id != 0) {
                yield return id;
            }
        }
    }
}
