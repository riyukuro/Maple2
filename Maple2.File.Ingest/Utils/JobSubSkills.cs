using System.Xml;

namespace Maple2.File.Ingest.Utils;

/// <summary>
/// The sub skills of the played client's job tree. The client reads them from its own table/job.xml
/// (&lt;job jobGroupID&gt;&lt;skills&gt;&lt;v skillID subSkillIDs&gt;, JobSkillData::Load, commonfiles/jobtable.cpp:97-125) and keeps a
/// book skill only when its job data has it (JobSkill::Init; SyncSubSkills, uiskillbookautodistributedialog.cpp:489-505).
/// The data pack's job table lists other sub skills: on KR Live 11 sub skills only the played client has (job 100:
/// 11000133, 11000134, 11000145, 11000146, 11000193), so the book the server sent lacked them.
/// </summary>
public static class JobSubSkills {
    /// <summary>Per job group, each main skill's sub skills, from the rows the feature and locale filter keep.</summary>
    public static Dictionary<int, Dictionary<int, int[]>> Played(XmlDocument job, Func<XmlElement, bool> available) {
        var result = new Dictionary<int, Dictionary<int, int[]>>();
        foreach (XmlElement group in (job.SelectNodes("/ms2/job")?.OfType<XmlElement>() ?? [])) {
            if (!available(group) || !int.TryParse(group.GetAttribute("jobGroupID"), out int code)) {
                continue;
            }
            Dictionary<int, int[]> skills = result.TryGetValue(code, out Dictionary<int, int[]>? found) ? found : result[code] = new Dictionary<int, int[]>();
            foreach (XmlElement row in (group.SelectNodes("skills/v")?.OfType<XmlElement>() ?? [])) {
                if (!available(row) || !int.TryParse(row.GetAttribute("skillID"), out int main) || main == 0) {
                    continue;
                }
                skills[main] = row.GetAttribute("subSkillIDs").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(part => int.TryParse(part, out int id) ? id : 0)
                    .Where(id => id != 0)
                    .ToArray();
            }
        }
        return result;
    }

    /// <summary>
    /// The data pack's sub skills of a main skill, then the played client's ones the job does not hold yet. taken holds
    /// the job's main skills and every sub skill of its pack rows; a played sub skill in it is left out, so the book
    /// holds each skill once (job 110's 11100001 and job 100's 11000082: main skills in the pack, sub skills of
    /// 11100061 and 11000081 in the client), and an added one joins it. The pack's sub skills the client lacks stay: the client
    /// drops them from its book (JobSkill::Init), and a cast of one is checked as before.
    /// </summary>
    public static int[] Merge(int[] pack, int[]? played, ISet<int> taken) {
        if (played == null || played.Length == 0) {
            return pack;
        }
        var result = new List<int>(pack);
        foreach (int id in played) {
            if (id != 0 && !result.Contains(id) && taken.Add(id)) {
                result.Add(id);
            }
        }
        return result.Count == pack.Length ? pack : result.ToArray();
    }

    /// <summary>The main skills and the sub skills of a job's pack rows.</summary>
    public static HashSet<int> Taken(IEnumerable<(int Main, int[] Sub)> rows) {
        var taken = new HashSet<int>();
        foreach ((int main, int[] sub) in rows) {
            taken.Add(main);
            taken.UnionWith(sub);
        }
        return taken;
    }
}
