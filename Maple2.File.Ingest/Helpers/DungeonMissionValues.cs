using System.Globalization;
using System.Xml;
using M2dXmlGenerator;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Helpers;

// The value1 of each dungeon mission (table/dungeonmission.xml) as whole numbers. The client reads it as a comma list
// of unsigned ids (LastHitNpc, KillNpc, GainBuff, DamageBySkill: XmlTokenList into std::set<unsigned>) or as one
// __int64 total (DamageToNpc), commonfiles/dungeonmissiondata.cpp. The parser's row has value1 as floats, which move
// ids above 2^24 (23200083 reads as 23200084), so the npc a LastHitNpc mission names never dies. A row is read when it
// is available for the locale and features (DungeonMissionDataTable::ReadFromXml keeps the first available row of an
// id); a fraction is cut, as the integer read stops at the point.
public static class DungeonMissionValues {
    public static Dictionary<int, long[]> Value1(XmlDocument table) {
        var results = new Dictionary<int, long[]>();
        XmlNodeList? rows = table.SelectNodes("ms2/DungeonMission");
        if (rows == null) {
            return results;
        }
        foreach (XmlNode node in rows) {
            if (node is not XmlElement row || !FeatureLocaleFilter.FeatureEnabled(row.GetAttribute("feature"))
                || !FeatureLocaleFilter.HasLocale(row.GetAttribute("locale"))) {
                continue;
            }
            if (!int.TryParse(row.GetAttribute("id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) || id == 0) {
                continue;
            }
            results.TryAdd(id, Whole(row.GetAttribute("value1")));
        }
        return results;
    }

    // The played client's missions the server's table lacks (have): the first available row of each id the client
    // builds, whose type the server runs. The server's pack is older than some played clients, whose rooms then name
    // missions only their own table has; without them such a room runs with no missions (no score, no rank). An
    // attribute the row leaves out is 0, as the parser reads it.
    public static List<DungeonMissionMetadata> ClientOnly(XmlDocument table, Func<XmlElement, bool> available, IReadOnlySet<int> have) {
        var results = new List<DungeonMissionMetadata>();
        HashSet<int> buildable = PlayedClientMissions.Buildable(table, available);
        var seen = new HashSet<int>();
        XmlNodeList? rows = table.SelectNodes("ms2/DungeonMission");
        if (rows == null) {
            return results;
        }
        foreach (XmlNode node in rows) {
            if (node is not XmlElement row || !available(row)
                || !int.TryParse(row.GetAttribute("id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)
                || row.GetAttribute("type").Length == 0 || !seen.Add(id)) {
                continue;
            }
            if (have.Contains(id) || !buildable.Contains(id) || !Enum.TryParse(row.GetAttribute("type"), out DungeonMissionType type)) {
                continue;
            }
            results.Add(new DungeonMissionMetadata(
                Id: id,
                Type: type,
                Value1: Whole(row.GetAttribute("value1")),
                Value2: Number(row.GetAttribute("value2")),
                MaxScore: (short) Number(row.GetAttribute("maxScore")),
                ApplyCount: (short) Number(row.GetAttribute("applyCount")),
                IsPenaltyType: row.GetAttribute("isPenaltyType") is "1" or "true"));
        }
        return results;
    }

    private static long[] Whole(string list) {
        var values = new List<long>();
        foreach (string token in list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) {
            if (decimal.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal value)) {
                values.Add((long) decimal.Truncate(value));
            }
        }
        return values.ToArray();
    }

    private static long Number(string value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long number) ? number : 0;
}
