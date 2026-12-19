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

    // The played client's missions the server's table lacks (have), from Rows. The server's pack is older than some
    // played clients, whose rooms then name missions only their own table has; without them such a room runs with no
    // missions (no score, no rank).
    public static List<DungeonMissionMetadata> ClientOnly(XmlDocument table, Func<XmlElement, bool> available, IReadOnlySet<int> have) {
        return Rows(table, available).Values.Where(mission => !have.Contains(mission.Id)).ToList();
    }

    // The played client's rows: the first available row of each id the client builds, whose type the server runs. An
    // attribute the row leaves out is 0, as the parser reads it.
    public static Dictionary<int, DungeonMissionMetadata> Rows(XmlDocument table, Func<XmlElement, bool> available) {
        var results = new Dictionary<int, DungeonMissionMetadata>();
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
            if (!buildable.Contains(id) || !Enum.TryParse(row.GetAttribute("type"), out DungeonMissionType type)) {
                continue;
            }
            results.Add(id, new DungeonMissionMetadata(
                Id: id,
                Type: type,
                Value1: Whole(row.GetAttribute("value1")),
                Value2: Number(row.GetAttribute("value2")),
                MaxScore: (short) Number(row.GetAttribute("maxScore")),
                // A missing applyCount is 0 here; the runtime takes at least 1 (DungeonMission, Math.Max), the client's
                // default (dungeonmissiondata.cpp:89).
                ApplyCount: (short) Number(row.GetAttribute("applyCount")),
                IsPenaltyType: row.GetAttribute("isPenaltyType") is "1" or "true"));
        }
        return results;
    }

    // The played rows over the server's missions: the client scores a mission (GetScore) and shows it from its own
    // row, so a mission both tables have takes the played row's values, and one only the played table has is added. An
    // id whose played type the server does not run is not in played, so the server's row stays.
    public static (int Added, int Changed) Merge(IDictionary<int, DungeonMissionMetadata> missions, IReadOnlyDictionary<int, DungeonMissionMetadata> played) {
        int added = 0, changed = 0;
        foreach ((int id, DungeonMissionMetadata row) in played) {
            if (!missions.TryGetValue(id, out DungeonMissionMetadata? mine)) {
                added++;
            } else if (!Same(mine, row)) {
                changed++;
            }
            missions[id] = row;
        }
        return (added, changed);
    }

    private static bool Same(DungeonMissionMetadata a, DungeonMissionMetadata b) =>
        a.Type == b.Type && a.Value1.SequenceEqual(b.Value1) && a.Value2 == b.Value2 && a.MaxScore == b.MaxScore
        && Math.Max((short) 1, a.ApplyCount) == Math.Max((short) 1, b.ApplyCount) && a.IsPenaltyType == b.IsPenaltyType;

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
