using System.Xml;
using Maple2.Model.Enum;

namespace Maple2.Model.Metadata;

// The quests the played client knows, read from that client's own quest table (questdata/questdata.xml). The client
// keeps a <quest> only when its feature is enabled (QuestDataTable::LoadQuestData, commonfiles/questdata.cpp:1797,
// with IsElementFeatureEnabled, commonfiles/commonutil.cpp:1034; no locale test); CQuest::Init
// (client/ms2/questmanager_1.cpp:127) fails for any other id. The quest list packet (Quest 0x16,
// CQuestManager::OnQuest @0x1416cbd90, client/ms2/questmanager_2.cpp) reads a quest's progress only after Init
// succeeded, so one unknown quest in the list shifts the read of every quest after it.
public static class PlayedClientQuests {
    public const string QuestTable = "questdata/questdata.xml";

    // The quest ids of the table. available is the feature filter.
    public static HashSet<int> Ids(XmlDocument questTable, Func<XmlElement, bool> available) {
        var ids = new HashSet<int>();
        XmlNodeList? quests = questTable.SelectNodes("ms2/quest");
        if (quests == null) {
            return ids;
        }
        foreach (XmlNode node in quests) {
            if (node is XmlElement quest && int.TryParse(quest.GetAttribute("id"), out int id) && id != 0 && available(quest)) {
                ids.Add(id);
            }
        }
        return ids;
    }

    // The start and complete npc of each quest of the table (<start npc>, <complete npc>; 0 when missing). The client
    // marks an npc with a quest's "!" or "?" and offers the quest in its talk only at these npcs
    // (CQuestManager::GetNpcQuestState, client/ms2/questmanager_2.cpp:1884, keyed by QuestData start and complete
    // npc), so the server takes them from the played client's table and not from its own quest files.
    public static Dictionary<int, (int Start, int Complete)> Npcs(XmlDocument questTable, Func<XmlElement, bool> available) {
        var npcs = new Dictionary<int, (int Start, int Complete)>();
        XmlNodeList? quests = questTable.SelectNodes("ms2/quest");
        if (quests == null) {
            return npcs;
        }
        foreach (XmlNode node in quests) {
            if (node is XmlElement quest && int.TryParse(quest.GetAttribute("id"), out int id) && id != 0 && available(quest)) {
                npcs[id] = (Npc(quest, "start"), Npc(quest, "complete"));
            }
        }
        return npcs;
    }

    // The requires of each quest of the table, from its <require> (a quest without one: every value at its default).
    // The client loads only this table (QuestDataTable::LoadQuestData, commonfiles/questdata.cpp:1797;
    // CQuestData::Load reads the attributes at :1324-1360) and offers a quest by it, so the server answers a quest
    // start by the same values and not by the data pack's quest file, which can belong to another client version.
    // guildLevel is -1 without the attribute, as QuestData keeps it; 0 is a require, no guild.
    public static Dictionary<int, PlayedRequire> Requires(XmlDocument questTable, Func<XmlElement, bool> available) {
        var requires = new Dictionary<int, PlayedRequire>();
        XmlNodeList? quests = questTable.SelectNodes("ms2/quest");
        if (quests == null) {
            return requires;
        }
        foreach (XmlNode node in quests) {
            if (node is not XmlElement quest || !int.TryParse(quest.GetAttribute("id"), out int id) || id == 0 || !available(quest)) {
                continue;
            }
            XmlElement? require = quest.SelectSingleNode("require") as XmlElement;
            string Attribute(string name) => require?.GetAttribute(name) ?? string.Empty;
            int guildLevel = int.TryParse(Attribute("guildLevel"), out int level) ? level : -1;
            requires[id] = new PlayedRequire(guildLevel, Number(Attribute("vip")) != 0, Ints(Attribute("equipment")),
                Level: (short) Number(Attribute("level")), MaxLevel: (short) Number(Attribute("maxLevel")),
                Job: Ints(Attribute("job")), Quest: Ints(Attribute("quest")), SelectableQuest: Ints(Attribute("selectableQuest")),
                Achievement: Number(Attribute("achievement")), AchievementGrade: Number(Attribute("achievementGrade")),
                GearScore: Number(Attribute("gearScore")), Unrequire: Ints(Attribute("unrequire")),
                UnrequireGroup: Ints(Attribute("unrequireGroup")), ProgressQuest: Ints(Attribute("progressQuest")));
        }
        return requires;
    }

    public record PlayedRequire(int GuildLevel, bool Vip, int[] Equipment, short Level = 0, short MaxLevel = 0, int[]? Job = null,
        int[]? Quest = null, int[]? SelectableQuest = null, int Achievement = 0, int AchievementGrade = 0, int GearScore = 0,
        int[]? Unrequire = null, int[]? UnrequireGroup = null, int[]? ProgressQuest = null);

    // The pack's require with the values the table row states laid over it: every field PlayedRequire holds. The
    // others (alliance, mastery, dungeon, weekday, mentor ... ) are read from the pack, which the table agrees on.
    public static QuestMetadataRequire Apply(QuestMetadataRequire require, PlayedRequire played) => require with {
        Level = played.Level,
        MaxLevel = played.MaxLevel,
        Job = (played.Job ?? []).Select(job => (JobCode) job).ToArray(),
        Quest = played.Quest ?? [],
        SelectableQuest = played.SelectableQuest ?? [],
        Achievement = played.Achievement,
        AchievementGrade = played.AchievementGrade,
        GearScore = played.GearScore,
        Unrequire = played.Unrequire is { Length: > 0 } ? played.Unrequire : null,
        UnrequireGroup = played.UnrequireGroup is { Length: > 0 } ? played.UnrequireGroup : null,
        ProgressQuest = played.ProgressQuest is { Length: > 0 } ? played.ProgressQuest : null,
        GuildLevel = played.GuildLevel,
        Vip = played.Vip,
        Equipment = played.Equipment.Length > 0 ? played.Equipment : null,
    };

    private static int Number(string value) => int.TryParse(value, out int number) ? number : 0;

    private static int[] Ints(string list) => list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(item => int.TryParse(item, out int number) ? number : 0).Where(number => number != 0).ToArray();

    private static int Npc(XmlElement quest, string element) =>
        quest.SelectSingleNode(element) is XmlElement node && int.TryParse(node.GetAttribute("npc"), out int npc) ? npc : 0;

    // Whether the server may start, list or send this quest: not when the played client lacks it
    // (QuestMetadataBasic.NotInPlayedClient). Without the mark every quest can be.
    public static bool Known(QuestMetadataBasic basic) => !basic.NotInPlayedClient;
}
