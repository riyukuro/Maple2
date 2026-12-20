using System.Xml;
using System.Xml.Linq;
using System.Xml.Serialization;
using Maple2.File.Ingest.Helpers;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.Parser.Xml.String;
using M2dXmlGenerator;
using Maple2.File.Parser;
using Maple2.File.Parser.Enum;
using Maple2.File.Parser.Xml.Achieve;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using ConditionType = Maple2.Model.Enum.ConditionType;
using ClientTables = Ms2.Formats.Tables;

namespace Maple2.File.Ingest.Mapper;

public class AchievementMapper : TypeMapper<AchievementMetadata> {
    private readonly AchieveParser parser;

    private readonly M2dReader? playedReader;

    public AchievementMapper(M2dReader xmlReader, M2dReader? playedReader = null) {
        parser = new AchieveParser(xmlReader);
        this.playedReader = playedReader;
    }

    private static bool RowAvailable(XmlElement node) =>
        FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"));

    protected override IEnumerable<AchievementMetadata> Map() {
        // The played client's trophies and whether it holds them locked (PlayedClientAchievements); empty without a
        // played client.
        Dictionary<int, bool> playedStates = playedReader == null ? []
            : PlayedClientAchievements.LockStates(
                playedReader.Files.Where(file => PlayedClientAchievements.IsAchieveFile(file.Name)).Select(file => playedReader.GetXmlDocument(file)),
                RowAvailable);
        IEnumerable<AchievementMetadata> pack = parser.Parse().Select(trophy => FromPack(trophy.Id, trophy.Name, trophy.Data, playedStates));
        if (playedReader == null || playedStates.Count == 0) {
            // No played client (the GMS2 profile): the data pack's trophies alone.
            foreach (AchievementMetadata trophy in pack) {
                yield return trophy;
            }
            yield break;
        }

        List<AchievementMetadata> packTrophies = pack.ToList();
        Dictionary<int, string> packNames = packTrophies.ToDictionary(trophy => trophy.Id, trophy => trophy.Name ?? "");
        Dictionary<int, string> playedNames = PlayedNames(playedReader);
        var dropped = new List<string>();
        List<AchievementMetadata> played = PlayedTrophies(
            playedReader.Files.Where(file => file.Name.StartsWith(PlayedClientAchievements.AchieveFolder)).Select(file => playedReader.GetString(file)),
            ClientTableFiles.RowPick(), playedStates,
            id => packNames.GetValueOrDefault(id) ?? playedNames.GetValueOrDefault(id, ""), dropped);

        var counts = new PlayedCounts();
        foreach (AchievementMetadata trophy in PlayedRowsWin(packTrophies, played, counts)) {
            yield return trophy;
        }
        Console.WriteLine($"achievements: {playedStates.Count(state => state.Value)} locked of {playedStates.Count} in the played client's achieve data; "
                          + $"{played.Count} read as the client reads them, {counts.Added} of them only in that client's pack (added), "
                          + $"{counts.Dropped} pack trophies the client lacks (dropped: {string.Join(",", counts.DroppedIds)}); "
                          + $"rows the client takes over the pack's: {counts.Same} same, condition {counts.Conditions}, reward {counts.Rewards}, grades {counts.Grades}, "
                          + $"account {counts.Account}, category tags {counts.Tags}, locked {counts.Locked} ({string.Join(" | ", counts.Examples)}); "
                          + $"ids the client has twice (its last row taken): {counts.Duplicates}"
                          + (dropped.Count == 0 ? "" : $"; rows the client does not load: {string.Join(" | ", dropped)}"));
    }

    // The data pack's trophy as the parser reads it (parser 2.3.7).
    private static AchievementMetadata FromPack(int id, string name, AchieveData data, IReadOnlyDictionary<int, bool> playedStates) {
        var grades = new Dictionary<int, AchievementMetadataGrade>();
        foreach (Grade grade in data.grade) {
            grades.Add(grade.value, new AchievementMetadataGrade(
                Grade: grade.value,
                Condition: new ConditionMetadata(
                    Type: (ConditionType) grade.condition.type,
                    Value: grade.condition.value == 0 ? 1 : grade.condition.value,
                    Codes: grade.condition.code.ConvertCodes(),
                    Target: grade.condition.target.ConvertCodes()),
                Reward: grade.reward is null || grade.reward.type == AchieveRewardType.unknown ? null : new AchievementMetadataReward(
                    Type: (AchievementRewardType) grade.reward.type,
                    Code: grade.reward.code,
                    Value: grade.reward.value,
                    Rank: grade.reward.rank,
                    SubJobLevel: grade.reward.subJobLevel)));
        }

        string[] tags = data.categoryTag;
        if (data.categoryTag.Length > 0) {
            // the first tag is the category the trophy window files it under; the tally goes by the id's digit
            tags = tags.Skip(1).ToArray();
        }
        return new AchievementMetadata(
            Id: id,
            Name: name,
            AccountWide: data.account,
            Category: CategoryOf(id),
            CategoryTags: tags,
            Grades: grades,
            Locked: PlayedClientAchievements.Locked(id, data.locking, playedStates),
            Type: id / 10000000);
    }

    // The client takes the type and category from the id (CAchieveData::Load, achievedata.cpp:910-911).
    private static AchievementCategory CategoryOf(int id) => ((id / 1000000) % 10) switch {
        1 => AchievementCategory.Combat,
        2 => AchievementCategory.Adventure,
        3 => AchievementCategory.Life,
        _ => AchievementCategory.None,
    };

    public sealed class PlayedCounts {
        public int Same, Conditions, Rewards, Grades, Account, Tags, Locked, Added, Dropped, Duplicates;
        public readonly List<int> DroppedIds = [];
        public readonly List<string> Examples = [];
    }

    // With a played client, its trophies are the server's: the client lists every trophy it loads in the trophy window
    // and counts and rewards them by its own rows, so for a trophy both have the played row wins (in the pack's order),
    // a trophy only the played client has is added after them, and a pack trophy the played client does not load is
    // dropped (the client never shows it, and the server neither counts nor rewards it). A dropped trophy's saved grades
    // stay in the database untouched: GameStorage reads only trophies with metadata (ToAchievement), counts only those
    // (GetAchievementInfo) and writes back only what it loaded, so they come back as they were if the id returns.
    public static IEnumerable<AchievementMetadata> PlayedRowsWin(IEnumerable<AchievementMetadata> pack, IReadOnlyList<AchievementMetadata> played, PlayedCounts counts) {
        // An id the played client has twice is its last row, as the client's load keeps it (s_mapData.SetAt, achievedata.cpp:972).
        var playedById = new Dictionary<int, AchievementMetadata>();
        foreach (AchievementMetadata trophy in played) {
            if (playedById.ContainsKey(trophy.Id)) {
                counts.Duplicates++;
            }
            playedById[trophy.Id] = trophy;
        }
        var seen = new HashSet<int>();
        foreach (AchievementMetadata packTrophy in pack) {
            if (!playedById.TryGetValue(packTrophy.Id, out AchievementMetadata? playedTrophy)) {
                counts.Dropped++;
                counts.DroppedIds.Add(packTrophy.Id);
                continue;
            }
            seen.Add(packTrophy.Id);
            Count(packTrophy, playedTrophy, counts);
            yield return playedTrophy;
        }
        foreach (AchievementMetadata playedTrophy in played) {
            if (seen.Add(playedTrophy.Id)) {
                counts.Added++;
                yield return playedById[playedTrophy.Id];
            }
        }
    }

    private static void Count(AchievementMetadata pack, AchievementMetadata played, PlayedCounts counts) {
        bool grades = !pack.Grades.Keys.SequenceEqual(played.Grades.Keys);
        bool conditions = false, rewards = false;
        foreach ((int grade, AchievementMetadataGrade playedGrade) in played.Grades) {
            if (!pack.Grades.TryGetValue(grade, out AchievementMetadataGrade? packGrade)) {
                continue;
            }
            conditions |= Json(packGrade.Condition) != Json(playedGrade.Condition);
            rewards |= Json(packGrade.Reward) != Json(playedGrade.Reward);
        }
        bool account = pack.AccountWide != played.AccountWide;
        bool tags = !pack.CategoryTags.SequenceEqual(played.CategoryTags);
        bool locked = pack.Locked != played.Locked;
        counts.Grades += grades ? 1 : 0;
        counts.Conditions += conditions ? 1 : 0;
        counts.Rewards += rewards ? 1 : 0;
        counts.Account += account ? 1 : 0;
        counts.Tags += tags ? 1 : 0;
        counts.Locked += locked ? 1 : 0;
        if (!grades && !conditions && !rewards && !account && !tags && !locked) {
            counts.Same++;
        } else if (counts.Examples.Count < 40) {
            counts.Examples.Add($"{played.Id}:" + string.Join("+", new[] {
                grades ? "grades" : null, conditions ? "condition" : null, rewards ? "reward" : null,
                account ? "account" : null, tags ? "tags" : null, locked ? "locked" : null,
            }.Where(field => field != null)));
        }
    }

    private static string Json(object? value) => System.Text.Json.JsonSerializer.Serialize(value);

    // The played pack's trophy names: a client pack keeps them at string/en/ (the data pack at en/).
    private static Dictionary<int, string> PlayedNames(M2dReader played) {
        PackFileEntry? nameEntry = played.Files.FirstOrDefault(file => file.Name == "string/en/achievename.xml")
                                   ?? played.Files.FirstOrDefault(file => file.Name == "en/achievename.xml");
        if (nameEntry != null && new XmlSerializer(typeof(StringMapping)).Deserialize(played.GetXmlReader(nameEntry)) is StringMapping mapping) {
            return mapping.key.ToDictionary(key => int.Parse(key.id), key => key.name);
        }
        return [];
    }

    // The played client's trophies, read as CAchieveData::Load (achievedata.cpp:876-975) reads each achieve/ file: the
    // rows of one id picked as FUN_14028faa0 picks them (pick: IsElementAvailable, SelectFeatureElement); a row of type 0
    // (id below 10000000) skipped; per grade the condition (CConditionCommonData::Load, conditionutil.cpp:322-345) and
    // the reward. A condition the client cannot load (a type name it does not know, case-sensitive: ConditionTypeFromName,
    // conditionutil.cpp:460) ends the file's load, so that trophy (and any later row of the file) is not loaded; its id
    // goes to dropped. name: the trophy's name. Locked: as PlayedClientAchievements decides for the played client.
    public static List<AchievementMetadata> PlayedTrophies(IEnumerable<string> files, ClientTables.RowPick pick,
            IReadOnlyDictionary<int, bool> playedStates, Func<int, string> name, List<string> dropped) {
        var trophies = new List<AchievementMetadata>();
        foreach (string text in files) {
            XElement? root = ClientTables.RowPick.Ms2Root(text);
            if (root == null) {
                continue;
            }
            foreach (XElement row in pick.Collect(root, "achieves", "id")) {
                AchievementMetadata? trophy = PlayedTrophy(row, playedStates, name, out string? error);
                if (error != null) {
                    dropped.Add(error);
                    break;
                }
                if (trophy != null) {
                    trophies.Add(trophy);
                }
            }
        }
        return trophies;
    }

    private static AchievementMetadata? PlayedTrophy(XElement row, IReadOnlyDictionary<int, bool> playedStates, Func<int, string> name, out string? error) {
        error = null;
        int id = Int(row, "id", 0);
        // m_nType = id / 10000000; type 0 is skipped (achievedata.cpp:910-913).
        if (id / 10000000 == 0) {
            return null;
        }
        var grades = new Dictionary<int, AchievementMetadataGrade>();
        foreach (XElement gradeRow in row.Elements("grade")) {
            int grade = Int(gradeRow, "value", 0);
            // A grade without a condition keeps the default one (type 0, goal 1: CConditionCommonData(), conditionutil.cpp:287).
            ConditionMetadata condition = new(ConditionType.unknown, 1, null, null);
            XElement? conditionRow = gradeRow.Element("condition");
            if (conditionRow != null) {
                string typeName = (string?) conditionRow.Attribute("type") ?? "";
                if (!TryConditionType(typeName, out ConditionType type)) {
                    error = $"{id} (condition type \"{typeName}\")";
                    return null;
                }
                long goal = Long(conditionRow, "value", 1);
                condition = new ConditionMetadata(
                    Type: type,
                    // A goal of 0 is read as 1, as the parser path does.
                    Value: goal == 0 ? 1 : goal,
                    Codes: ConditionParameters((string?) conditionRow.Attribute("code")),
                    Target: ConditionParameters((string?) conditionRow.Attribute("target")),
                    PartyCount: Int(conditionRow, "partyCount", 0),
                    GuildPartyCount: Int(conditionRow, "guildPartyCount", 0));
            }
            AchievementMetadataReward? reward = null;
            XElement? rewardRow = gradeRow.Element("reward");
            // Unk_ReadRewardType (ParseRewardType, achievedata.cpp:1133-1162): the type by name in any case, else 0 (none).
            if (rewardRow != null && RewardType((string?) rewardRow.Attribute("type")) is { } rewardType) {
                reward = new AchievementMetadataReward(
                    Type: rewardType,
                    Code: Int(rewardRow, "code", 0),
                    Value: Int(rewardRow, "value", 0),
                    // Unk_ReadRank (achievedata.cpp:552): left at the reward's default 1 (achievedata.cpp:672) when missing.
                    Rank: Int(rewardRow, "rank", 1),
                    // subJobLevel 1 is the awakening tree; any other value the first (achievedata.cpp:938-942).
                    SubJobLevel: Int(rewardRow, "subJobLevel", 0));
            }
            // A repeated grade replaces the earlier one (m_mapGrade.SetAt, achievedata.cpp:967).
            grades[grade] = new AchievementMetadataGrade(grade, condition, reward);
        }
        bool account = false;
        string? accountText = (string?) row.Attribute("account");
        // XmlGetBool: true/yes/1, false/no/0 in any case; else as it was.
        if (accountText != null && (accountText.Equals("true", StringComparison.OrdinalIgnoreCase) || accountText.Equals("yes", StringComparison.OrdinalIgnoreCase) || accountText == "1")) {
            account = true;
        }
        string[] tags = ((string?) row.Attribute("categoryTag") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(tag => tag.Trim()).ToArray();
        return new AchievementMetadata(
            Id: id,
            Name: name(id),
            AccountWide: account,
            Category: CategoryOf(id),
            // the first tag is the category the trophy window files it under; the tally goes by the id's digit
            CategoryTags: tags.Skip(1).ToArray(),
            Grades: grades,
            Locked: PlayedClientAchievements.Locked(id, Int(row, "locking", 0) != 0, playedStates),
            Type: id / 10000000);
    }

    // ConditionTypeFromName (conditionutil.cpp:460): the client's names (AddCondition, conditionutil.cpp:501-830), exact
    // case. The server's enum carries every one of them (321) by the same name; unknown is the server's alone.
    private static bool TryConditionType(string name, out ConditionType type) {
        type = ConditionType.unknown;
        return name.Length > 0 && char.IsLetter(name[0]) && Enum.TryParse(name, false, out type) && Enum.IsDefined(type)
               && type != ConditionType.unknown;
    }

    private static AchievementRewardType? RewardType(string? name) {
        return !string.IsNullOrEmpty(name) && char.IsLetter(name[0]) && Enum.TryParse(name, true, out AchievementRewardType type)
               && Enum.IsDefined(type) && type != AchievementRewardType.none ? type : null;
    }

    // A code or target the client ignores when empty or "0" (conditionutil.cpp:336-339): no parameter, any value
    // matches. Otherwise the comma items as the parser splits them (trimmed, empty ones skipped), read by ConvertCodes.
    private static ConditionMetadata.Parameters? ConditionParameters(string? text) {
        if (string.IsNullOrEmpty(text) || text == "0") {
            return null;
        }
        return text.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(item => item.Trim()).ToArray().ConvertCodes();
    }

    // XmlGetAttr into an int: sscanf "%d", the leading number; the default when missing or not a number.
    private static int Int(XElement row, string name, int fallback) {
        return ScanLong((string?) row.Attribute(name), out long value) ? unchecked((int) value) : fallback;
    }

    private static long Long(XElement row, string name, long fallback) {
        return ScanLong((string?) row.Attribute(name), out long value) ? value : fallback;
    }

    private static bool ScanLong(string? text, out long value) {
        value = 0;
        if (text == null) {
            return false;
        }
        int i = 0;
        while (i < text.Length && char.IsWhiteSpace(text[i])) {
            i++;
        }
        bool negative = false;
        if (i < text.Length && (text[i] == '-' || text[i] == '+')) {
            negative = text[i++] == '-';
        }
        int start = i;
        for (; i < text.Length && text[i] >= '0' && text[i] <= '9'; i++) {
            value = unchecked(value * 10 + (text[i] - '0'));
        }
        if (i == start) {
            return false;
        }
        value = negative ? -value : value;
        return true;
    }
}
