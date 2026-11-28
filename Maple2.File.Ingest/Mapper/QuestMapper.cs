using System.Diagnostics;
using M2dXmlGenerator;
using Maple2.File.IO;
using Maple2.File.Parser;
using Maple2.File.Parser.Enum;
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

    public QuestMapper(M2dReader xmlReader, string language, M2dReader? playedReader = null) {
        parser = new QuestParser(xmlReader, language);
        this.playedReader = playedReader;
        this.language = language;
    }

    // The data pack's quests, then the quests of the played client's table that the pack does not have, from the
    // played client's own quest files. KR Live: 89 of the client's quests are not in the pack, 70000025 (the
    // level 70 guide quest of ExtendLevel80, autoStart) among them; the client lists it at every field entry
    // (Quest 8) and the server never had it.
    private IEnumerable<(int Id, string Name, QuestData Data)> Quests(HashSet<int>? known, Action playedOnly) {
        M2dReader? played = playedReader;
        return PackThenPlayed(parser.Parse(), played == null ? null : () => PlayedQuests(played),
            quest => quest.Id, known, playedOnly);
    }

    // The played client's quests: its own quest files, then the rows of its quest table (QuestTable,
    // questdata/questdata.xml, which the client loads) whose feature is on. A newer client keeps some quests only in
    // that table: the restored KR client has no quest file for 10003449-10003458 and 10003461 (the main quest after
    // 10003448, EpicApocalypse03), so the server never had them and dropped the client's auto start of 10003449.
    private IEnumerable<(int Id, string Name, QuestData Data)> PlayedQuests(M2dReader played) {
        var questParser = new QuestParser(played, language);
        bool hasTable = played.Files.Any(file => string.Equals(file.Name, PlayedClientQuests.QuestTable, StringComparison.OrdinalIgnoreCase));
        return PlayedQuests(questParser.Parse(), hasTable ? questParser.ParseNew() : null, FeatureLocaleFilter.FeatureEnabled);
    }

    // The quest files' entries, then the table rows whose feature is enabled (QuestDataTable::LoadQuestData keeps a
    // row only when IsElementFeatureEnabled, without a locale test). An id is read once: the first entry wins.
    public static IEnumerable<(int Id, string Name, QuestData Data)> PlayedQuests(IEnumerable<(int Id, string Name, QuestData Data)> files,
            IEnumerable<(int Id, string Name, QuestDataNew Data)>? table, Func<string, bool> featureEnabled) {
        var ids = new HashSet<int>();
        foreach ((int Id, string Name, QuestData Data) quest in files) {
            if (ids.Add(quest.Id)) {
                yield return quest;
            }
        }
        if (table == null) {
            yield break;
        }
        foreach ((int id, string name, QuestDataNew data) in table) {
            if (featureEnabled(data.Feature) && ids.Add(id)) {
                yield return (id, name, data);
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
        // playedRequires: the guildLevel, vip and equipment requires, which the parser does not read; without a played
        // client no quest has them.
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
        int notInPlayed = 0, inPlayed = 0, npcChanged = 0, playedOnly = 0;
        foreach ((int id, string name, QuestData data) in Quests(known, () => playedOnly++)) {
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
                    GuideMaxLevel: data.guide?.guideMaxLevel ?? 0
                ),
                Require: new QuestMetadataRequire(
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
                    GuildLevel: playedRequire?.GuildLevel ?? -1,
                    Mentor: data.require.mentor != 0,
                    Mentee: data.require.mentee != 0,
                    Vip: playedRequire?.Vip ?? false,
                    Equipment: playedRequire is { Equipment.Length: > 0 } ? playedRequire.Equipment : null
                ),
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
            Console.WriteLine($"quests: {notInPlayed} not in the played client's quest table (the server neither starts, offers nor sends them), {inPlayed} in it, {npcChanged} with the start or complete npc of that table, {playedOnly} from the played client's own quest files or quest table");
        }
    }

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
}
