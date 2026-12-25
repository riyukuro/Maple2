using System.Diagnostics;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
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
    private readonly M2dReader packReader;
    private readonly M2dReader? playedReader;
    private readonly string language;
    private readonly PlayedClientGuard? guard;

    public QuestMapper(M2dReader xmlReader, string language, M2dReader? playedReader = null, PlayedClientGuard? guard = null) {
        parser = new QuestParser(xmlReader, language);
        packReader = xmlReader;
        this.playedReader = playedReader;
        this.language = language;
        this.guard = guard;
    }

    // The data pack's quests, each replaced by the row of the played client's quest table when that table has the quest
    // (PlayedOverPack), then the quests of that table the pack lacks (PlayedQuests). The client reads only the table
    // (QuestDataTable::LoadQuestData, questdata.cpp:1800; CQuestData::Load, :1278-1512, reads every field this mapper
    // maps from it), so its row is the quest the client shows: the pack row is kept only for a quest the table lacks.
    // The name stays the pack's where it has one (the table's names come from the client's string files).
    // compare(pack, table) gets both rows of every quest the table replaces.
    // Restored KR client at Live (409 features on): 225 of the client's quests are not in the pack, 70000025 (the
    // level 70 guide quest of ExtendLevel80, autoStart) among them; the client lists it at every field entry
    // (Quest 8) and the server never had it. 89 of them have a quest file, 136 are only in the table.
    private IEnumerable<(int Id, string Name, QuestData Data)> Quests(HashSet<int>? known, Action playedOnly, Action<QuestData, QuestData> compare) {
        M2dReader? played = playedReader;
        return PlayedOverPack(parser.Parse(), played == null ? null : () => PlayedQuests(played),
            quest => quest.Id, known, (pack, table) => {
                compare(pack.Data, table.Data);
                return (table.Id, string.IsNullOrEmpty(pack.Name) ? table.Name : pack.Name, table.Data);
            }, playedOnly);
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

    // Whether a quest file's remote accept names a type. The parser also takes a number as one, so useRemote="1" was read
    // as cinematic; the client knows only the names (FUN_1407513c0, commonfiles/questdata.cpp:2772) and reads a number
    // as no remote accept, and its own quest table has none written so.
    public static bool NamesRemoteAccept(System.Xml.XmlDocument questFile) =>
        questFile.SelectNodes("//remoteAccept")?.OfType<System.Xml.XmlElement>().Any(accept =>
            Enum.GetNames<Maple2.Model.Enum.QuestRemoteType>().Contains(accept.GetAttribute("useRemote"), StringComparer.OrdinalIgnoreCase)) ?? false;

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

    // The pack's entries, each one whose id is in known replaced by merge(pack entry, played entry) of the played entry
    // with that id, then the played entries whose id is in known and not in the pack (each id once, the first played
    // entry of an id wins). Without known or played: the pack's entries as they are.
    public static IEnumerable<T> PlayedOverPack<T>(IEnumerable<T> pack, Func<IEnumerable<T>>? played, Func<T, int> id,
            ISet<int>? known, Func<T, T, T> merge, Action? playedOnly = null) {
        if (known == null || played == null) {
            foreach (T entry in pack) {
                yield return entry;
            }
            yield break;
        }
        var playedById = new Dictionary<int, T>();
        var order = new List<int>();
        foreach (T entry in played()) {
            if (known.Contains(id(entry)) && playedById.TryAdd(id(entry), entry)) {
                order.Add(id(entry));
            }
        }
        var packIds = new HashSet<int>();
        foreach (T entry in pack) {
            if (!packIds.Add(id(entry))) {
                // A duplicate pack id is skipped (the first wins); without played data every pack entry is kept.
                continue;
            }
            yield return playedById.TryGetValue(id(entry), out T? row) ? merge(entry, row) : entry;
        }
        foreach (int playedId in order) {
            if (!packIds.Contains(playedId)) {
                playedOnly?.Invoke();
                yield return playedById[playedId];
            }
        }
    }

    // Every quest field this mapper maps, as text, so that the pack row and the table row of one quest can be compared:
    // the ingest log counts, per field, the quests whose table value (the one taken) differs from the pack's.
    public static readonly IReadOnlyList<(string Field, Func<QuestData, string> Value)> Fields = [
        ("exp", quest => $"{quest.completeReward.exp}"),
        ("money", quest => $"{quest.completeReward.money}"),
        ("relative exp/meso", quest => $"{quest.completeReward.relativeExp}/{quest.completeReward.relativeMeso}"),
        ("other complete reward", quest => {
            Reward reward = quest.completeReward;
            return $"{reward.guildFund}/{reward.guildExp}/{reward.guildCoin}/{reward.karma}/{reward.lu}/{reward.menteeCoin}/{reward.missionPoint}/{reward.useMainFamePoint}/{reward.weddingExp}";
        }),
        ("complete reward items", quest => RewardItems(quest.completeReward)),
        ("accept reward items", quest => RewardItems(quest.acceptReward)),
        ("account", quest => $"{quest.basic.account}"),
        ("standardLevel", quest => $"{quest.basic.standardLevel}"),
        ("require level", quest => $"{quest.require.level}/{quest.require.maxLevel}"),
        ("require job", quest => Join(quest.require.job)),
        ("require quest", quest => $"{Join(quest.require.quest)}|{Join(quest.require.selectableQuest)}"),
        ("other require", quest => {
            Require require = quest.require;
            return $"{require.achievement}/{require.achievementGrade}/{Join(require.unreqAchievement)}/{require.gearScore}/{require.groupID}/" +
                   $"{require.alliance}/{require.fameGrade}/{require.masteryType}/{require.masteryGrade}/{Join(require.unrequireGroup)}/" +
                   $"{Join(require.unrequire)}/{Join(require.progressQuest)}/{require.guildNpcLevel}/{Join(require.dayOfWeek)}/{require.dungeon}/" +
                   $"{require.unrequireDungeon}/{require.enterDungeon}/{Join(require.dungeonBeginner)}/{Join(require.subJob)}/{require.mentor}/{require.mentee}";
        }),
        ("conditions", quest => string.Join(";", quest.condition.Select(condition =>
            $"{condition.type}:{(condition.value == 0 ? 1 : condition.value)}:{Join(condition.code)}:{Join(condition.target)}:{condition.partyCount}:{condition.guildPartyCount}"))),
        ("start npc", quest => $"{quest.start?.npc ?? 0}"),
        ("complete npc", quest => $"{quest.complete?.npc ?? 0}"),
        ("complete maps", quest => Join(quest.complete?.map)),
        ("other basic", quest => {
            Basic basic = quest.basic;
            return $"{basic.chapterID}/{basic.questType}/{basic.autoStart}/{basic.disableGiveup}/{basic.exceptChapterClear}/{basic.eventTag}/{basic.locking}/" +
                   $"{basic.usePostbox}/{basic.useReEntryHiddenMap}/{basic.repeatable}/{basic.usePeriod}/{basic.alliance}/{basic.rank}/{Join(basic.property)}";
        }),
        ("progress maps", quest => Join(quest.progressMap.progressMap)),
        ("guide", quest => $"{quest.guide?.guideType}/{quest.guide?.guideGroup}/{quest.guide?.guideMinLevel}/{quest.guide?.guideMaxLevel}"),
        ("remote accept/complete", quest => $"{quest.remoteAccept.useRemote}/{quest.remoteAccept.requireField}/" +
                                            $"{quest.remoteComplete.useRemote}/{quest.remoteComplete.requireField}/{quest.remoteComplete.requireDungeonClear}"),
        ("go to npc/dungeon", quest => $"{quest.gotoNpc.enable}/{quest.gotoNpc.gotoField}/{quest.gotoNpc.gotoPortal}/" +
                                       $"{quest.gotoDungeon.state}/{quest.gotoDungeon.gotoDungeon}/{quest.gotoDungeon.gotoInstanceID}"),
        ("dispatch", quest => quest.dispatch == null ? string.Empty : $"{quest.dispatch.type}/{quest.dispatch.field}/{quest.dispatch.portal}/{quest.dispatch.script}"),
        ("mentoring", quest => quest.mentoringMission == null || string.IsNullOrEmpty(quest.mentoringMission.mentoringIcon) ? string.Empty
            : $"{quest.mentoringMission.openingDay}/{quest.mentoringMission.mentoringSeason}"),
        ("summon portal", quest => $"{quest.summonPortal.fieldID}/{quest.summonPortal.portalID}"),
        ("event mission", quest => quest.eventMission.@event ?? string.Empty),
    ];

    // The fields (Fields) whose value differs between two rows of one quest.
    public static IEnumerable<string> Differences(QuestData pack, QuestData table) =>
        Fields.Where(field => field.Value(pack) != field.Value(table)).Select(field => field.Field);

    // The items the server gives (Convert): those given to every job, then those given to the jobs they suit.
    private static string RewardItems(Reward reward) {
        QuestMetadataReward converted = Convert(reward);
        return $"{string.Join(",", converted.EssentialItem.Select(item => $"{item.Id}/{item.Rarity}/{item.Amount}"))}|" +
               $"{string.Join(",", converted.EssentialJobItem.Select(item => $"{item.Id}/{item.Rarity}/{item.Amount}"))}";
    }

    private static string Join<T>(IEnumerable<T>? values) => values == null ? string.Empty : string.Join(",", values);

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
        int notInPlayed = 0, inPlayed = 0, npcChanged = 0, playedOnly = 0, requireChanged = 0, fromTable = 0;
        // Per field, the quests whose table value differs from the pack's (the table's is taken).
        Dictionary<string, int> tableDiffers = Fields.ToDictionary(field => field.Field, _ => 0);
        List<(int Id, string Name, QuestData Data)> quests = Quests(known, () => playedOnly++, (pack, table) => {
            fromTable++;
            foreach (string field in Differences(pack, table)) {
                tableDiffers[field]++;
            }
        }).ToList();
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
        Dictionary<string, Maple2.File.IO.Crypto.Common.PackFileEntry> questFiles = packReader.Files
            .Where(file => file.Name.StartsWith("quest/", StringComparison.OrdinalIgnoreCase))
            .GroupBy(file => Path.GetFileNameWithoutExtension(file.Name), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(files => files.Key, files => files.First(), StringComparer.OrdinalIgnoreCase);
        foreach ((int id, string name, QuestData data) in quests) {
            if (leftOut.ContainsKey(id)) {
                continue;
            }
            // Read once more only for the quests the parser gives a remote accept.
            var remoteAccept = (Maple2.Model.Enum.QuestRemoteType) data.remoteAccept.useRemote;
            if (remoteAccept != Maple2.Model.Enum.QuestRemoteType.None && (known == null || !known.Contains(id)) &&
                questFiles.TryGetValue($"{id:D8}", out Maple2.File.IO.Crypto.Common.PackFileEntry? questFile) &&
                !NamesRemoteAccept(packReader.GetXmlDocument(questFile))) {
                remoteAccept = Maple2.Model.Enum.QuestRemoteType.None;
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
                    Weekdays: data.require.dayOfWeek.Length > 0 ? ParsedDays.Read(data.require.dayOfWeek, $"quest {id}").Select(day => (int) day).ToArray() : null,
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
                    Type: remoteAccept,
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
            Console.WriteLine($"quests: {fromTable} read from the played client's quest table over the pack's quest file; quests whose table value differs from the pack's, per field: " +
                              string.Join(", ", tableDiffers.Select(pair => $"{pair.Key} {pair.Value}")) +
                              "; the pack row is kept only for quests the table lacks (its tabIndex, notify, navigation, complete fieldID and accept reward money/exp are never mapped)");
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
