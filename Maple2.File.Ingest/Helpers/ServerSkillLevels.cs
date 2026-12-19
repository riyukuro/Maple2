using Maple2.File.IO;
using Maple2.File.Parser;
using Maple2.File.Parser.Xml.Skill;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Helpers;

/// <summary>
/// The levels of each skill the skill ingest (SkillMapper) puts in the server's skill table: every level of a data
/// pack skill that has a basic, and with a played client the levels of 1 and up of its skill data
/// (PlayedClientSkills.SelectSkills) that SkillMapper adds. An NPC skill at a level not in it has no skill on the
/// server (SkillMetadata.TryGet fails, FieldNpc leaves the AI's slot empty).
/// </summary>
public static class ServerSkillLevels {
    public static Dictionary<int, short[]> Read(M2dReader xmlReader, string language, M2dReader? playedReader) {
        var levels = new Dictionary<int, SortedSet<short>>();
        foreach ((int id, string _, SkillData data) in new SkillParser(xmlReader, language).Parse()) {
            if (data.basic == null) continue;
            SortedSet<short> values = levels.TryGetValue(id, out SortedSet<short>? set) ? set : levels[id] = [];
            foreach (var level in data.level) {
                values.Add(level.value);
            }
        }
        if (playedReader != null) {
            var played = PlayedClientSkills.SelectSkills(playedReader.Files.Where(file => PlayedClientSkills.IsSkillFile(file.Name))
                .Select(file => playedReader.GetXmlDocument(file)), ClientListedRows.Available);
            foreach ((int id, (_, List<(short Value, System.Xml.XmlElement Level)> playedLevels)) in played) {
                foreach ((short value, _) in playedLevels.Where(level => level.Value >= 1)) {
                    (levels.TryGetValue(id, out SortedSet<short>? set) ? set : levels[id] = []).Add(value);
                }
            }
        }
        return levels.Where(entry => entry.Value.Count > 0).ToDictionary(entry => entry.Key, entry => entry.Value.ToArray());
    }
}
