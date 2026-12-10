using System.Diagnostics;
using M2dXmlGenerator;
using Maple2.File.IO;
using Maple2.File.Parser;
using Maple2.File.Parser.Enum;
using Maple2.File.Parser.Tools;
using Maple2.File.Parser.Xml.Quest;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using ConditionType = Maple2.Model.Enum.ConditionType;
using ExpType = Maple2.Model.Enum.ExpType;

namespace Maple2.File.Ingest.Mapper;

public class QuestMapper : TypeMapper<QuestMetadata> {
    private readonly QuestParser parser;
    private readonly M2dReader? playedReader;
    private readonly string language;
    private readonly PlayedClientGuard? guard;

    public QuestMapper(M2dReader xmlReader, string language, M2dReader? playedReader = null, PlayedClientGuard? guard = null) {
        parser = new QuestParser(xmlReader, language);
        this.playedReader = playedReader;
        this.language = language;
        this.guard = guard;
    }

    // The data pack's quests, then the quests of the played client's table that the pack does not have (PlayedQuests).
    // Restored KR client at Live (409 features on): 225 of the client's quests are not in the pack, 70000025 (the
    // level 70 guide quest of ExtendLevel80, autoStart) among them; the client lists it at every field entry
    // (Quest 8) and the server never had it. 89 of them have a quest file, 136 are only in the table.
    private IEnumerable<(int Id, string Name, QuestData Data)> Quests(HashSet<int>? known, Action playedOnly) {
        M2dReader? played = playedReader;
        return PackThenPlayed(parser.Parse(), played == null ? null : () => PlayedQuests(played),
            quest => quest.Id, known, playedOnly);
    }

    // The played client's quests: the rows of its quest table (QuestTable, questdata/questdata.xml, the only quest data
    // the client loads: QuestDataTable::LoadQuestData, questdata.cpp:1800) whose feature is on, then its own quest files
    // for the ids the table lacks (all of them when the pack has no table). A newer client keeps some quests only in that
    // table: the restored KR client has no quest file for 10003449-10003458 and 10003461 (the main quest after 10003448,
    // EpicApocalypse03), so the server never had them and dropped the client's auto start of 10003449.
    private IEnumerable<(int Id, string Name, QuestData Data)> PlayedQuests(M2dReader played) {
        var questParser = new QuestParser(played, language);
        Maple2.File.IO.Crypto.Common.PackFileEntry? table = played.Files.FirstOrDefault(file =>
            string.Equals(file.Name, PlayedClientQuests.QuestTable, StringComparison.OrdinalIgnoreCase));
        IEnumerable<(int Id, string Name, QuestDataNew Data)>? rows = null;
        if (table != null) {
            Dictionary<int, string> names = questParser.ParseQuestDescriptions();
            rows = ReadQuestTable(played.GetString(table), FeatureLocaleFilter.FeatureEnabled)
                .Select(row => (row.id, names.GetValueOrDefault(row.id, string.Empty), row));
        }
        return PlayedQuests(questParser.Parse(), rows, FeatureLocaleFilter.FeatureEnabled);
    }

    private static readonly System.Xml.Serialization.XmlSerializer QuestTableSerializer = new(typeof(QuestDataRootNew));

    // The rows of the played client's quest table, read from that exact entry (QuestParser.ParseNew opens the first
    // entry whose name ends in questdata.xml, parser 2.3.7). The parser's quest file shape misses two things of a table
    // row: the id is an attribute of <quest> (basic has no questID), and the reward items are <v> children
    // (questdata.cpp:1425-1440, QuestRewardItem::LoadXml keeps an item whose feature is on, :895). The complete reward's
    // items are one list the client shows to the jobs each item suits (FUN_140748050: uilevelupguidedialog.cpp:606), the
    // server's essentialJobItem rows; the accept reward's items are given as they are, its essentialItem rows.
    public static List<QuestDataNew> ReadQuestTable(string xml, Func<string, bool> featureEnabled) {
        string sanitized = Sanitizer.SanitizeQuest(xml);
        using var reader = System.Xml.XmlReader.Create(new StringReader(sanitized));
        List<QuestDataNew> rows = (QuestTableSerializer.Deserialize(reader) as QuestDataRootNew)?.quests ?? [];
        var document = new System.Xml.XmlDocument();
        document.LoadXml(sanitized);
        System.Xml.XmlNodeList? nodes = document.DocumentElement?.SelectNodes("quest");
        if (nodes == null || nodes.Count != rows.Count) {
            throw new InvalidDataException($"{PlayedClientQuests.QuestTable}: {rows.Count} rows read, {nodes?.Count ?? 0} quest nodes");
        }
        for (int i = 0; i < rows.Count; i++) {
            QuestDataNew row = rows[i];
            var node = (System.Xml.XmlElement) nodes[i]!;
            row.basic.questID = row.id;
            row.completeReward.essentialJobItem.AddRange(TableRewardItems(node, "completeReward", featureEnabled));
            row.acceptReward.essentialItem.AddRange(TableRewardItems(node, "acceptReward", featureEnabled));
        }
        return rows;
    }

    private static IEnumerable<Reward.Item> TableRewardItems(System.Xml.XmlElement quest, string reward, Func<string, bool> featureEnabled) {
        if (quest.SelectSingleNode(reward) is not System.Xml.XmlElement element) {
            yield break;
        }
        foreach (System.Xml.XmlElement item in element.SelectNodes("v")!.OfType<System.Xml.XmlElement>()) {
            if (!featureEnabled(item.GetAttribute("feature"))) {
                continue;
            }
            yield return new Reward.Item {
                code = int.TryParse(item.GetAttribute("code"), out int code) ? code : 0,
                rank = int.TryParse(item.GetAttribute("rank"), out int rank) ? rank : 1,
                count = int.TryParse(item.GetAttribute("count"), out int count) ? count : 0,
            };
        }
    }

    // The table rows whose feature is enabled (QuestDataTable::LoadQuestData keeps a row only when
    // IsElementFeatureEnabled, without a locale test), then the quest files' entries. An id is read once: the table row
    // wins over a quest file, as the client reads only the table.
    public static IEnumerable<(int Id, string Name, QuestData Data)> PlayedQuests(IEnumerable<(int Id, string Name, QuestData Data)> files,
            IEnumerable<(int Id, string Name, QuestDataNew Data)>? table, Func<string, bool> featureEnabled) {
        var ids = new HashSet<int>();
        if (table != null) {
            foreach ((int id, string name, QuestDataNew data) in table) {
                if (featureEnabled(data.Feature) && ids.Add(id)) {
                    yield return (id, name, data);
                }
            }
        }
        foreach ((int Id, string Name, QuestData Data) quest in files) {
            if (ids.Add(quest.Id)) {
                yield return quest;
            }
        }
    }

    // The pack's entries, then the played entries whose id is in known and not in the pack (each id once).
    public static IEnumerable<T> PackThenPlayed<T>(IEnumerable<T> pack, Func<IEnumerable<T>>? played, Func<T, int> id,
            ISet<int>? known, Action? playedOnly = null) {
        var packIds = new HashSet<int>();
        foreach (T entry in pack) {
            packIds.Add(id(entry));
            yield return entry;
        }
        if (known == null || played == null) {
            yield break;
        }
        foreach (T entry in played()) {
            if (known.Contains(id(entry)) && packIds.Add(id(entry))) {
                playedOnly?.Invoke();
                yield return entry;
            }
        }
    }

    protected override IEnumerable<QuestMetadata> Map() {
        // The quests of the played client's quest table (PlayedClientQuests); null without a played client or when
        // its pack has no quest table, and then no quest is marked.
        // playedNpcs: the start and complete npcs of that table, which the client's quest marks and talks follow.
        HashSet<int>? known = null;
        Dictionary<int, (int Start, int Complete)>? playedNpcs = null;
        // playedRequires: the requires of the table's quests, which win over the pack's quest files; without a played
        // client the pack's stand and guildLevel, vip and equipment (which its parser does not read) are not set.
        Dictionary<int, PlayedClientQuests.PlayedRequire>? playedRequires = null;
        Maple2.File.IO.Crypto.Common.PackFileEntry? entry = playedReader?.Files.FirstOrDefault(file =>
            string.Equals(file.Name, PlayedClientQuests.QuestTable, StringComparison.OrdinalIgnoreCase));
        if (playedReader != null && entry != null) {
            System.Xml.XmlDocument questTable = playedReader.GetXmlDocument(entry);
            Func<System.Xml.XmlElement, bool> available = node => FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature"));
            known = PlayedClientQuests.Ids(questTable, available);
            playedNpcs = PlayedClientQuests.Npcs(questTable, available);
            playedRequires = PlayedClientQuests.Requires(questTable, available);
            if (known.Count == 0) {
                known = null;
                playedNpcs = null;
            }
        }
        int notInPlayed = 0, inPlayed = 0, npcChanged = 0, playedOnly = 0, requireChanged = 0;
        List<(int Id, string Name, QuestData Data)> quests = Quests(known, () => playedOnly++).ToList();
        // The quests the played client cannot finish (PlayedClientQuestGuard), judged by the npcs and requires the
        // quest gets below: the played table's where it has the quest, else the quest file's.
        IReadOnlyDictionary<int, string> leftOut = guard?.LeftOut(quests.Select(quest => {
            (int Start, int Complete) npcs = playedNpcs != null && playedNpcs.TryGetValue(quest.Id, out (int Start, int Complete) table)
                ? table : (quest.Data.start?.npc ?? 0, quest.Data.complete?.npc ?? 0);
            PlayedClientQuests.PlayedRequire? require = playedRequires?.GetValueOrDefault(quest.Id);
            return (quest.Id, npcs.Start, npcs.Complete,
                require != null ? require.Quest ?? [] : quest.Data.require.quest ?? [],
                require != null ? require.SelectableQuest ?? [] : quest.Data.require.selectableQuest ?? []);
        })) ?? new Dictionary<int, string>();
        if (guard != null) {
            foreach ((int id, string reason) in leftOut.OrderBy(pair => pair.Key)) {
                Console.WriteLine($"quests: {id} left out: {reason}");
            }
            Console.WriteLine($"quests: {leftOut.Count} left out as not playable in the played client");
        }
        foreach ((int id, string name, QuestData data) in quests) {
            if (leftOut.ContainsKey(id)) {
                continue;
            }
            bool notInPlayedClient = known != null && !known.Contains(id);
            if (known != null) {
                if (notInPlayedClient) notInPlayed++;
                else inPlayed++;
            }
            Debug.Assert(Enum.IsDefined((QuestType) data.basic.questType), $"Invalid QuestType: {data.basic.questType}");
            int startNpc = data.start?.npc ?? 0, completeNpc = data.complete?.npc ?? 0;
            if (playedNpcs != null && playedNpcs.TryGetValue(id, out (int Start, int Complete) played) &&
                (played.Start != startNpc || played.Complete != completeNpc)) {
                startNpc = played.Start;
                completeNpc = played.Complete;
                npcChanged++;
            }
            var unrequiredAchievement = (0, 0);
            if (data.require.unreqAchievement.Length == 2 &&
                int.TryParse(data.require.unreqAchievement[0], out int achievementId) &&
                int.TryParse(data.require.unreqAchievement[1], out int grade)) {
                unrequiredAchievement = (achievementId, grade);
            }
            PlayedClientQuests.PlayedRequire? playedRequire = playedRequires?.GetValueOrDefault(id);
            yield return new QuestMetadata(
                Id: id,
                Name: name,
                Basic: new QuestMetadataBasic(
                    ChapterId: data.basic.chapterID,
                    Type: (QuestType) data.basic.questType,
                    Account: data.basic.account,
                    StandardLevel: data.basic.standardLevel,
                    Forfeitable: !data.basic.disableGiveup,
                    EventTag: data.basic.eventTag,
                    AutoStart: data.basic.autoStart,
                    Disabled: data.basic.locking,
                    UsePostbox: data.basic.usePostbox,
                    StartNpc: startNpc,
                    CompleteNpc: completeNpc,
                    CompleteMaps: data.complete?.map,
                    ProgressMaps: data.progressMap.progressMap,
                    UseReEntryHiddenMap: data.basic.useReEntryHiddenMap,
                    NotInPlayedClient: notInPlayedClient,
                    Repeat: data.basic.repeatable,
                    ResetWeekday: QuestPeriod.ResetWeekday(data.basic.usePeriod),
                    DurationMinutes: QuestPeriod.DurationMinutes(data.basic.usePeriod),
                    Alliance: (Maple2.Model.Enum.AllianceType) (int) data.basic.alliance,
                    Rank: (int) data.basic.rank,
                    CompletionTicket: data.basic.property != null && data.basic.property.Contains(QuestPropertyType.availablecompletionticket),
                    GuideType: (int) (data.guide?.guideType ?? 0),
                    GuideGroup: (int) (data.guide?.guideGroup ?? 0),
                    GuideMinLevel: data.guide?.guideMinLevel ?? 0,
                    GuideMaxLevel: data.guide?.guideMaxLevel ?? 0,
                    ExceptChapterClear: data.basic.exceptChapterClear
                ),
                Require: ApplyPlayed(new QuestMetadataRequire(
                    Level: data.require.level,
                    MaxLevel: data.require.maxLevel,
                    Job: data.require.job.Select(job => (JobCode) job).ToArray(),
                    Quest: data.require.quest,
                    SelectableQuest: data.require.selectableQuest,
                    Achievement: data.require.achievement,
                    AchievementGrade: data.require.achievementGrade,
                    UnrequiredAchievement: unrequiredAchievement,
                    GearScore: data.require.gearScore,
                    GroupId: data.require.groupID,
                    FameAlliance: TableMapper.ParseAlliance(data.require.alliance ?? string.Empty),
                    FameGrade: data.require.fameGrade,
                    MasteryType: (Maple2.Model.Enum.MasteryType) (int) data.require.masteryType,
                    MasteryGrade: data.require.masteryGrade,
                    UnrequireGroup: data.require.unrequireGroup.Length > 0 ? data.require.unrequireGroup : null,
                    Unrequire: data.require.unrequire.Length > 0 ? data.require.unrequire : null,
                    ProgressQuest: data.require.progressQuest.Length > 0 ? data.require.progressQuest : null,
                    GuildNpcLevel: data.require.guildNpcLevel,
                    Weekdays: data.require.dayOfWeek.Length > 0 ? data.require.dayOfWeek.Select(day => (int) day).ToArray() : null,
                    Dungeon: data.require.dungeon,
                    UnrequireDungeon: data.require.unrequireDungeon,
                    EnterDungeon: data.require.enterDungeon,
                    DungeonBeginner: data.require.dungeonBeginner.Length > 0 ? data.require.dungeonBeginner : null,
                    SubJob: data.require.subJob.Length > 0 ? data.require.subJob.Select(job => (int) job).ToArray() : null,
                    Mentor: data.require.mentor != 0,
                    Mentee: data.require.mentee != 0,
                    Vip: false,
                    Equipment: null
                ), playedRequire, () => requireChanged++),
                AcceptReward: Convert(data.acceptReward),
                CompleteReward: Convert(data.completeReward),
                RemoteAccept: new QuestRemoteAccept(
                    Type: (QuestRemoteType) data.remoteAccept.useRemote,
                    MapId: data.remoteAccept.requireField
                ),
                RemoteComplete: new QuestRemoteComplete(
                    Type: (QuestRemoteType) data.remoteComplete.useRemote,
                    MapId: data.remoteComplete.requireField,
                    RequireDungeonClear: data.remoteComplete.requireDungeonClear > 0
                ),
                GoToNpc: new QuestMetadataGoToNpc(
                    Enabled: data.gotoNpc.enable,
                    MapId: data.gotoNpc.gotoField,
                    PortalId: data.gotoNpc.gotoPortal),
                GoToDungeon: new QuestMetadataGoToDungeon(
                    State: (QuestState) data.gotoDungeon.state,
                    MapId: data.gotoDungeon.gotoDungeon,
                    InstanceId: data.gotoDungeon.gotoInstanceID),
                Dispatch: data.dispatch == null ? null : new QuestDispatch(
                    Type: Enum.TryParse(data.dispatch.type, true, out QuestDispatchType dispatchType) ? dispatchType : QuestDispatchType.None,
                    MapId: data.dispatch.field,
                    PortalId: data.dispatch.portal,
                    Script: data.dispatch.script
                ),
                Mentoring: data.mentoringMission == null || string.IsNullOrEmpty(data.mentoringMission.mentoringIcon) ? null : new QuestMentoringMission(
                    OpeningDay: data.mentoringMission.openingDay,
                    Season: data.mentoringMission.mentoringSeason
                ),
                SummonPortal: data.summonPortal is { fieldID: 0, portalID: 0 } ? null : new QuestSummonPortal(
                    MapId: data.summonPortal.fieldID,
                    PortalId: data.summonPortal.portalID
                ),
                EventMissionType: Enum.TryParse(data.eventMission.@event, true, out QuestEventMissionType eventMissionType) ? eventMissionType : QuestEventMissionType.none,
                Conditions: data.condition.Select(condition => new ConditionMetadata(
                    Type: (ConditionType) condition.type,
                    Value: condition.value == 0 ? 1 : condition.value,
                    Codes: condition.code.ConvertCodes(),
                    Target: condition.target.ConvertCodes(),
                    PartyCount: condition.partyCount,
                    GuildPartyCount: condition.guildPartyCount
                )).ToArray()
            );
        }
        if (known != null) {
            Console.WriteLine($"quests: {notInPlayed} not in the played client's quest table (the server neither starts, offers nor sends them), {inPlayed} in it, {npcChanged} with the start or complete npc of that table, {requireChanged} with a require of that table that differs from the quest file's, {playedOnly} from the played client's quest table");
        }
    }

    // The require of the played client's table over the pack's (PlayedClientQuests.Apply); counted when it changes.
    private static QuestMetadataRequire ApplyPlayed(QuestMetadataRequire require, PlayedClientQuests.PlayedRequire? played, Action changed) {
        if (played == null) {
            return require;
        }
        QuestMetadataRequire result = PlayedClientQuests.Apply(require, played);
        if (!RequireEquals(require, result)) {
            changed();
        }
        return result;
    }

    private static bool RequireEquals(QuestMetadataRequire a, QuestMetadataRequire b) =>
        a.Level == b.Level && a.MaxLevel == b.MaxLevel && a.Job.SequenceEqual(b.Job) && a.Quest.SequenceEqual(b.Quest) &&
        a.SelectableQuest.SequenceEqual(b.SelectableQuest) && a.Achievement == b.Achievement && a.AchievementGrade == b.AchievementGrade &&
        a.GearScore == b.GearScore && (a.Unrequire ?? []).SequenceEqual(b.Unrequire ?? []) &&
        (a.UnrequireGroup ?? []).SequenceEqual(b.UnrequireGroup ?? []) && (a.ProgressQuest ?? []).SequenceEqual(b.ProgressQuest ?? []) &&
        a.GuildLevel == b.GuildLevel && a.Vip == b.Vip && (a.Equipment ?? []).SequenceEqual(b.Equipment ?? []);

    private static QuestMetadataReward Convert(Reward reward) {
        List<Reward.Item> essentialItem = reward.essentialItem;
        List<Reward.Item> essentialJobItem = reward.essentialJobItem;
        if (FeatureLocaleFilter.FeatureEnabled("GlobalQuestRewardItem")) {
            essentialItem = reward.globalEssentialItem.Count > 0 ? reward.globalEssentialItem : essentialItem;
            essentialJobItem = reward.globalEssentialJobItem.Count > 0 ? reward.globalEssentialJobItem : essentialJobItem;
        }

        return new QuestMetadataReward(
            Meso: reward.money,
            Exp: reward.exp,
            RelativeExp: ToExpType(reward.relativeExp),
            GuildFund: reward.guildFund,
            GuildExp: reward.guildExp,
            GuildCoin: reward.guildCoin,
            Treva: reward.karma,
            Rue: reward.lu,
            MenteeCoin: reward.menteeCoin,
            MissionPoint: reward.missionPoint,
            EssentialItem: essentialItem.Select(item =>
                new QuestMetadataReward.Item(item.code, item.rank, item.count)).ToList(),
            EssentialJobItem: essentialJobItem.Select(item =>
                new QuestMetadataReward.Item(item.code, item.rank, item.count)).ToList(),
            UseMainFamePoint: reward.useMainFamePoint,
            RelativeMeso: (int) reward.relativeMeso,
            WeddingExp: reward.weddingExp
        );
    }

    private static ExpType ToExpType(RelativeExp commonExpType) {
        if (Enum.TryParse(commonExpType.ToString(), out ExpType expType)) {
            return expType;
        }
        return ExpType.none;
    }

    // What the quest guard needs from the mappers that ran before (MS2_PLAYED_CLIENT_XML only): the maps each npc is
    // placed on, the maps each quest's script functions move the player to, and which maps the played client lacks
    // (marked NotInPlayedClient, or not built at all).
    public sealed class PlayedClientGuard {
        private readonly Dictionary<int, HashSet<int>> npcMaps;
        private readonly Dictionary<int, HashSet<int>> moveMaps;
        private readonly Func<int, bool> lacks;

        public IReadOnlyDictionary<int, HashSet<int>> NpcMaps => npcMaps;
        public IReadOnlyDictionary<int, HashSet<int>> MoveMaps => moveMaps;
        public bool Lacks(int mapId) => lacks(mapId);

        public PlayedClientGuard(Dictionary<int, HashSet<int>> npcMaps, Dictionary<int, HashSet<int>> moveMaps, Func<int, bool> lacks) {
            this.npcMaps = npcMaps;
            this.moveMaps = moveMaps;
            this.lacks = lacks;
        }

        // maps: every map built, with its xblock and whether it is marked NotInPlayedClient.
        public static PlayedClientGuard From(IEnumerable<(int Id, string XBlock, bool NotInPlayedClient)> maps, IEnumerable<MapEntity> entities,
                                             IEnumerable<ServerTableMetadata> serverTables) {
            var open = new HashSet<int>();
            var xblockMaps = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            foreach ((int mapId, string xblock, bool notInPlayedClient) in maps) {
                if (!notInPlayedClient) {
                    open.Add(mapId);
                }
                if (!xblockMaps.TryGetValue(xblock, out List<int>? ids)) {
                    xblockMaps[xblock] = ids = [];
                }
                ids.Add(mapId);
            }

            var npcMaps = new Dictionary<int, HashSet<int>>();
            foreach (MapEntity entity in entities) {
                if (entity.Block is not SpawnPointNPC spawn || !xblockMaps.TryGetValue(entity.XBlock, out List<int>? ids)) {
                    continue;
                }
                foreach (SpawnPointNPCListEntry entry in spawn.NpcList) {
                    if (!npcMaps.TryGetValue(entry.NpcId, out HashSet<int>? set)) {
                        npcMaps[entry.NpcId] = set = [];
                    }
                    set.UnionWith(ids);
                }
            }

            var moveMaps = new Dictionary<int, HashSet<int>>();
            foreach (ServerTableMetadata table in serverTables) {
                if (table.Table is not ScriptFunctionTable functions) {
                    continue;
                }
                foreach (Dictionary<int, Dictionary<int, ScriptFunctionMetadata>> scripts in functions.Entries.Values) {
                    foreach (ScriptFunctionMetadata function in scripts.Values.SelectMany(byFunction => byFunction.Values)) {
                        if (function.Type != ScriptType.Quest || function.MoveMapId == 0) {
                            continue;
                        }
                        if (!moveMaps.TryGetValue(function.Id, out HashSet<int>? set)) {
                            moveMaps[function.Id] = set = [];
                        }
                        set.Add(function.MoveMapId);
                    }
                }
            }
            return new PlayedClientGuard(npcMaps, moveMaps, mapId => !open.Contains(mapId));
        }

        // quests: id, start npc, complete npc, required quests, selectable quests.
        public Dictionary<int, string> LeftOut(IEnumerable<(int Id, int StartNpc, int CompleteNpc, int[] Require, int[] Selectable)> quests) {
            return PlayedClientQuestGuard.LeftOut(quests.Select(quest => new PlayedClientQuestGuard.Quest(
                Id: quest.Id,
                StartNpc: quest.StartNpc,
                CompleteNpc: quest.CompleteNpc,
                RequireQuests: quest.Require,
                SelectableQuests: quest.Selectable,
                MoveMapIds: moveMaps.TryGetValue(quest.Id, out HashSet<int>? set) ? set : [])), npcMaps, lacks);
        }
    }
}
