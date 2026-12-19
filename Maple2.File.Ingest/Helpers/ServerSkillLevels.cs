using Maple2.File.IO;
using Maple2.File.Parser;
using Maple2.File.Parser.Xml.Skill;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Helpers;

/// <summary>
/// The levels of each skill the skill ingest (SkillMapper) puts in the server's skill table: every level of a data
/// pack skill that has a basic, and with a played client the levels of 1 and up of its skill data
/// (PlayedClientSkills.SelectSkills) that SkillMapper adds. A data pack skill with no basic is not in the table, and
/// SkillMapper adds no played levels for it either. An NPC skill at a level not in it has no skill on the server
/// (SkillMetadata.TryGet fails, FieldNpc leaves the AI's slot empty).
/// </summary>
public static class ServerSkillLevels {
    public static Dictionary<int, short[]> Read(M2dReader xmlReader, string language, M2dReader? playedReader) {
        IEnumerable<(int Id, bool HasBasic, IEnumerable<short> Levels)> pack = new SkillParser(xmlReader, language).Parse()
            .Select(skill => (skill.Item1, skill.Item3.basic != null, skill.Item3.level.Select(level => level.value)));
        IEnumerable<(int Id, IEnumerable<short> Levels)> played = [];
        if (playedReader != null) {
            played = PlayedClientSkills.SelectSkills(playedReader.Files.Where(file => PlayedClientSkills.IsSkillFile(file.Name))
                    .Select(file => playedReader.GetXmlDocument(file)), ClientListedRows.Available)
                .Select(entry => (entry.Key, entry.Value.Levels.Select(level => level.Value)));
        }
        return Merge(pack, played);
    }

    /// <summary>
    /// SkillMapper's rule over the data pack's skills and the played client's: every level of a pack skill with a basic,
    /// plus each played level of 1 and up, except for an id the pack has with no basic (SkillMapper skips the pack skill
    /// and, since the pack has the id, the played one as well).
    /// </summary>
    public static Dictionary<int, short[]> Merge(IEnumerable<(int Id, bool HasBasic, IEnumerable<short> Levels)> pack,
            IEnumerable<(int Id, IEnumerable<short> Levels)> played) {
        var levels = new Dictionary<int, SortedSet<short>>();
        var noBasic = new HashSet<int>();
        foreach ((int id, bool hasBasic, IEnumerable<short> packLevels) in pack) {
            if (!hasBasic) {
                noBasic.Add(id);
                continue;
            }
            SortedSet<short> values = levels.TryGetValue(id, out SortedSet<short>? set) ? set : levels[id] = [];
            values.UnionWith(packLevels);
        }
        foreach ((int id, IEnumerable<short> playedLevels) in played) {
            if (noBasic.Contains(id) && !levels.ContainsKey(id)) {
                continue;
            }
            SortedSet<short> values = levels.TryGetValue(id, out SortedSet<short>? set) ? set : levels[id] = [];
            values.UnionWith(playedLevels.Where(value => value >= 1));
        }
        return levels.Where(entry => entry.Value.Count > 0).ToDictionary(entry => entry.Key, entry => entry.Value.ToArray());
    }
}
