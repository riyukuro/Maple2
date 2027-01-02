using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Rates;
using Maple2.Server.Game.LuaFunctions;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools;
using Maple2.Tools.Extensions;
using Serilog;

namespace Maple2.Server.Game.Manager;

public sealed class QuestManager {
    private const int BATCH_SIZE = 200;
    private readonly GameSession session;

    private readonly IDictionary<int, Quest> accountValues;
    private readonly IDictionary<int, Quest> characterValues;

    private readonly HashSet<ConditionType> throttleStates = [
        ConditionType.fall, ConditionType.swim, ConditionType.swimtime, ConditionType.run, ConditionType.stay_cube, ConditionType.survive_cube,
        ConditionType.crawl, ConditionType.glide, ConditionType.climb, ConditionType.ropetime, ConditionType.laddertime,
        ConditionType.holdtime, ConditionType.riding, ConditionType.emotiontime,
    ];

    private readonly ILogger logger = Log.Logger.ForContext<QuestManager>();

    // The alliance mission lists last sent (AllianceMissions, Quest 0x1F and 0x20) and the period each holds.
    private readonly HashSet<int> dailyMissions = [];
    private readonly HashSet<int> weeklyMissions = [];
    private DateTime dailyMissionsStart;
    private DateTime weeklyMissionsStart;
    // The missions (AllianceMissions.IsMission) and their weekly reset day, read once.
    private List<QuestMetadata>? missionMetadata;
    private int missionWeekday;

    public QuestManager(GameSession session) {
        this.session = session;

        using GameStorage.Request db = session.GameStorage.Context();
        accountValues = db.GetQuests(session.AccountId);
        characterValues = db.GetQuests(session.CharacterId);
    }

    // The auto start quests the player can start now. At login EnterServer calls it once every manager its requires
    // read is made (the guild's quest npc level, the equips, the dungeon records, the gear score after the stats
    // refresh) and after the entry's save, with notify false: the quest list (Quest 0x15 then 0x16) follows at once and
    // carries the new quests, and 0x15 drops every quest the client held (CQuestManager::OnQuest,
    // questmanager_2.cpp:948-958), so a start packet before it is lost. Later (an epic restart) each new quest, the
    // account's as well, goes out as its start packet (Quest 2, questmanager_2.cpp:1004-1022).
    public void StartAutoQuests(bool notify = true) {
        using GameStorage.Request db = session.GameStorage.Context();
        Initialize(db, notify);
    }

    public void Load(bool includeAllianceMissions = true) {
        DropEndedMissions(DateTime.Now);
        DropDailyQuests(DateTime.Now, false);
        // The held items are counted again on login (a counter stored before held counts, or items moved since).
        foreach (Quest quest in HeldCandidates(AnyHeld)) {
            CountHeld(quest, AnyHeld);
        }
        session.Send(QuestPacket.LoadExploration(session.Config.ExplorationProgress, MissionAttackCount()));
        if (includeAllianceMissions) {
            LoadAllianceMissions();
        }

        // A stored quest the played client lacks stays stored but is not sent: the client would read the list wrong
        // from it on (PlayedClientQuests).
        foreach (ImmutableList<Quest> batch in accountValues.Values.Where(quest => PlayedClientQuests.Known(quest.Metadata.Basic)).Batch(BATCH_SIZE)) {
            session.Send(QuestPacket.LoadQuestStates(batch));
        }
        foreach (ImmutableList<Quest> batch in characterValues.Values.Where(quest => PlayedClientQuests.Known(quest.Metadata.Basic)).Batch(BATCH_SIZE)) {
            session.Send(QuestPacket.LoadQuestStates(batch));
        }
        session.Send(QuestPacket.LoadQuests(Array.Empty<int>()));
        // After the list: the client takes each grant's Start as a new quest.
        GrantDailyQuests(DateTime.Now);
    }

    // The quests of the live stamp cards (StampEvent). They are event missions with an event tag that no quest tag
    // event carries; the card is their event, so the server starts them while it is live, and completes them
    // when their conditions are met: the card's dialog has no action for either, it only shows a stamp as done
    // once its quest is rewarded.
    private HashSet<int> StampQuests() {
        return stampQuests ??= StampEventRules.Quests(session.FindEvent(GameEventType.StampEvent)
            .Select(gameEvent => gameEvent.Metadata.Data).OfType<StampEvent>());
    }
    private HashSet<int>? stampQuests;

    // A stamp quest is completed on the update that fills its last counter. When that completion fails (a full
    // inventory), or the quest starts with nothing left to count, no later update comes: every started stamp quest
    // that can be completed is tried again here, on each field entry and before a claim on the card.
    public void CompleteStampQuests() {
        if (StampQuests().Count == 0) {
            return;
        }
        foreach (Quest quest in accountValues.Values.Concat(characterValues.Values).ToList()) {
            if (quest.State == QuestState.Started && StampQuests().Contains(quest.Id) && CanComplete(quest)) {
                Complete(quest);
            }
        }
    }

    // A field mission is completed on the update that fills its last counter, as a stamp quest is; no later update
    // comes. A completion that failed (a full inventory, a reset being stored) is tried again on each field entry.
    public void CompleteFieldMissions() {
        foreach (Quest quest in accountValues.Values.Concat(characterValues.Values).ToList()) {
            if (quest.State == QuestState.Started && quest.Metadata.Basic.Type == QuestType.FieldMission && CanComplete(quest)) {
                CompleteAutomatic(quest);
            }
        }
    }

    // The completion of an update that filled the last counter (a field mission, a stamp quest). One a reset being
    // stored refused (Complete rolled it back, its save not waiting on the field thread) comes back 2 s later on the
    // field's queue, as often as needed while the session plays on that field, as SavePurchase does; one try again
    // per quest is queued. A session that left the field tries it again at its next field entry. The quest is
    // completed only when its row is stored, so a try again of a quest completed since does nothing. The try again
    // takes only the quest the session still holds: the reset that refused it may drop it (a daily mission of a stamp
    // card), and a dropped one is not completed (no reward, no row written back); one started again since is
    // another quest. It used to be refused for good: the full counters took no later update.
    private static readonly TimeSpan CompleteRetryDelay = TimeSpan.FromSeconds(2);
    private HashSet<int>? completeRetries;
    private bool completeResetRefused;
    // The last Complete was refused because the bag does not hold the quest's items (it sent the answer).
    private bool completeItemsMissing;

    // CQuestManager m_field180: a dungeon or mini game result was shown on this field. The client sets it when the
    // result window (UIDungeonRewardDialog) closes (MarkField180, questmanager_2.cpp:1664, called from its vfunc_67,
    // uidungeonrewarddialog.cpp:341) and clears it at the field's fade-in (FUN_1416ca670, questmanager_2.cpp:717); a
    // remote complete with requireDungeonClear is offered only while it is set (CStoryQuest::FUN_14180fc80 through
    // FUN_1416d0760, stringtable.cpp:342-345). The server cannot see the window close: it sets the mark when it sends
    // the result, which the window's close follows, and clears it at field entry (QuestRules.CanCompleteAt).
    public bool DungeonResultMarked { get; private set; }

    public void MarkDungeonResult() => DungeonResultMarked = true;

    public void ClearDungeonResultMark() => DungeonResultMarked = false;

    // An update reached inside a store of this session (an item an event claim's AfterCommit gives, a stack taken in a
    // purchase's, a quest a reset step starts) completes once that store has given its lock back (GameSession.AfterStore),
    // at once outside one: the completion's own store was refused there, as the World's account lock is not re-entrant.
    // What the store did meanwhile may have changed the quest, so it is checked again then.
    private void CompleteAutomatic(Quest quest) {
        session.AfterStore(() => {
            if (CompletesNow(quest)) {
                CompleteOrRetry(quest);
            }
        });
    }

    private bool CompletesNow(Quest quest) => Holds(quest) && quest.State == QuestState.Started && CanComplete(quest);

    private void CompleteOrRetry(Quest quest) {
        if (Complete(quest) || !completeResetRefused) {
            return;
        }
        if (session.Field is { } field && (completeRetries ??= []).Add(quest.Id)) {
            field.Scheduler.Schedule(() => CompleteRetry(field, quest), CompleteRetryDelay);
        }
    }

    private void CompleteRetry(FieldManager field, Quest quest) {
        completeRetries?.Remove(quest.Id);
        if (session.PlaysOn(field) && CompletesNow(quest)) {
            CompleteAutomatic(quest);
        }
    }

    // The session holds this quest object (not dropped, not started again since).
    private bool Holds(Quest quest) {
        IDictionary<int, Quest> values = quest.Metadata.Basic.Account > 0 ? accountValues : characterValues;
        return values.TryGetValue(quest.Id, out Quest? held) && ReferenceEquals(held, quest);
    }

    private void Initialize(GameStorage.Request db, bool notify) {
        IEnumerable<QuestMetadata> quests = session.QuestMetadata.GetQuests();
        foreach (QuestMetadata metadata in quests) {
            // A live card's quest is started whether or not it is an auto start quest (the replayed card's are).
            bool stampQuest = StampQuests().Contains(metadata.Id);
            if ((!metadata.Basic.AutoStart && !stampQuest) ||
                metadata.Basic.Type == QuestType.FieldMission) {
                continue;
            }

            // Event missions should only be started through the event.
            if (metadata.EventMissionType != QuestEventMissionType.none && !stampQuest) {
                continue;
            }

            if (metadata.Basic.CompleteNpc != 0 && !stampQuest) {
                continue;
            }

            if (metadata.Basic.CompleteMaps != null && metadata.Basic.CompleteMaps.Length != 0 && !stampQuest) {
                continue;
            }

            if (!PlayedClientQuests.Known(metadata.Basic)) {
                continue;
            }

            if (!CanStart(metadata)) {
                continue;
            }

            if (characterValues.ContainsKey(metadata.Id) || accountValues.ContainsKey(metadata.Id)) {
                continue;
            }

            var quest = new Quest(metadata) {
                Track = true,
                State = QuestState.Started,
                StartTime = DateTime.Now.ToEpochSeconds(),
            };

            for (int i = 0; i < metadata.Conditions.Length; i++) {
                quest.Conditions.Add(i, new Quest.Condition(metadata.Conditions[i]));
            }
            QuestRules.CountLevelAtStart(quest.Conditions.Values, session.Player.Value.Character.Level);
            CountMapAtStart(quest);

            long ownerId = metadata.Basic.Account > 0 ? session.AccountId : session.CharacterId;
            quest = db.CreateQuest(ownerId, quest);
            if (quest == null) {
                continue;
            }

            Add(quest);
            if (!notify) {
                continue;
            }
            session.Send(QuestPacket.Start(quest));
            OfferDispatch(quest, QuestDispatchType.MonologueAccept);
        }
    }

    // The current field's "map" count for a quest started there (QuestRules.CountMapAtStart). Only once the field's
    // entry was counted: a start before it (the login's auto start quests) is counted by the entry, so none counts twice.
    // A field mission counts where the entry's count would (FieldMissionCounts). True when a counter moved.
    private bool CountMapAtStart(Quest quest) {
        int mapId = session.EntryCountedMapId;
        if (mapId == 0 || !FieldMissionCounts(quest, mapId, 0)) {
            return false;
        }
        return QuestRules.CountMapAtStart(quest.Conditions.Values, metadata => metadata.Check(session, codeLong: mapId));
    }

    // The dispatch box of a quest (Quest sub-type 20): the client raises it once for a quest whose dispatch is
    // monologueAccept when the quest's start packet arrives (CStoryQuest::DecodeStart, stringtable.cpp:197, kind 3) and
    // for one whose dispatch is monologueComplete when its completion arrives (CStoryQuest::Complete, :241, kind 4): the
    // client reads monologueAccept as 3 and monologueComplete as 4 (FUN_140751330, commonfiles/questdata.cpp:2758), and
    // its yes button sends the quest id and that kind (CQuestManager::SendQuestMode20, questmanager_2.cpp:1795). The
    // server keeps the offers it sent until they are answered; a quest of another dispatch type gets no box (a direct
    // one moves the player at once, DirectDispatch).
    private readonly Dictionary<int, QuestDispatchType> dispatchOffers = new();

    private void OfferDispatch(Quest quest, QuestDispatchType when) {
        if (quest.Metadata.Dispatch is { } dispatch && dispatch.Type == when && dispatch.MapId != 0) {
            dispatchOffers[quest.Id] = when;
        } else {
            dispatchOffers.Remove(quest.Id);
        }
    }

    // The dispatch the box of this quest and kind offered, taken; null when none was offered.
    public QuestDispatch? TakeDispatch(int questId, int kind) {
        if (!dispatchOffers.TryGetValue(questId, out QuestDispatchType when) || !QuestRules.IsDispatchKind(when, kind) ||
            !TryGetQuest(questId, out Quest? quest) || quest.Metadata.Dispatch is not { } dispatch) {
            return null;
        }
        dispatchOffers.Remove(questId);
        return dispatch;
    }

    // A quest whose dispatch is directAccept or directComplete moves the player itself, with no box: the client arms
    // its box only for the monologue types (CStoryQuest::DecodeStart, stringtable.cpp:197; CStoryQuest::Complete, :241)
    // and does nothing for the direct ones (directAccept 1, directComplete 2, FUN_140751330, questdata.cpp:2758), so the
    // move is the server's. KMS2 moves at once after the start packet (91000020 to 91000026, started in 2000422: Quest 2,
    // then the dispatch map's RequestFieldEnter in the same moment) and after the completion's rewards (40002790: Quest
    // 4, the reward packets, then GameToGame to the instanced 52000188), and on the other phase not at all; here it is
    // the last step of the start and of the completion. Portal 0, or a portal the map lacks, gives the map's spawn
    // point, where KMS2 placed the player (91000020 to 2000062 portal 0; 91000026 to 2000269 portal 1, which that map
    // does not have): the field change does that (FieldManager.SpawnPlayer). In the map the player stands in, the
    // player is placed at the portal with no field change, as a trigger's move_user to its own map does
    // (TriggerContext.MoveUser); with no such portal nothing moves. A move to another server ends the session here at
    // once (Migrate's Disconnect leaves the field), so a trigger of the field that warps on the quest's state (52100013
    // on 50100090) no longer finds the player: one move.
    private void DirectDispatch(Quest quest, QuestDispatchType when) {
        if (QuestRules.DirectDispatch(quest.Metadata.Dispatch, when) is not { } dispatch) {
            return;
        }
        if (session.Field is { } field && field.MapId == dispatch.MapId) {
            if (field.TryGetPortal(dispatch.PortalId, out FieldPortal? portal)) {
                session.Player.MoveToPortal(portal);
            }
            return;
        }
        // A map the data has no field for (KR 10003474 names 52100403, whose field row is empty) cannot be loaded: the
        // move would end in the client's error box. The quest's state and rewards stay as they are; only the move is
        // left out, with no box, as the client shows none for a direct dispatch.
        if (!session.MapMetadata.TryGet(dispatch.MapId, out _)) {
            logger.Warning("Quest {QuestId}: the {Type} dispatch map {MapId} cannot be loaded, the move is skipped", quest.Id, when, dispatch.MapId);
            return;
        }
        session.SendDispatchMove(dispatch.MapId, QuestRules.DispatchPortal(dispatch.PortalId));
    }

    /// <summary>
    /// Adds a quest to the quest manager.
    /// </summary>
    /// <param name="quest">Quest to add</param>
    private void Add(Quest quest) {
        if (quest.Metadata.Basic.Account > 0) {
            accountValues.Add(quest.Id, quest);
            return;
        }
        characterValues.Add(quest.Id, quest);
    }

    /// <summary>
    /// Starts a new quest (or prexisting if repeatable).
    /// </summary>
    /// <param name="take">The bag stacks the start uses up (the scroll that gives the quest), stored taken with the started quest.</param>
    public QuestError Start(int questId, bool bypassRequirements = false, IReadOnlyList<(long Uid, int Amount)>? take = null) {
        QuestError error = PrepareStart(questId, bypassRequirements, out QuestStart? start);
        if (start == null) {
            return error;
        }
        if (!bypassRequirements && start.AcceptItems.Count > 0 && !session.Item.Inventory.CanAdd(start.AcceptItems)) {
            return QuestError.s_quest_error_inventory_full;
        }
        return StoreStarts([start], take);
    }

    /// <summary>
    /// Starts all of the quests, or none of them when one is refused or their items do not fit the bag together.
    /// </summary>
    /// <param name="take">The bag stacks the starts use up (the scroll that gives the quests), stored taken with all of them.</param>
    public QuestError StartAll(IEnumerable<int> questIds, IReadOnlyList<(long Uid, int Amount)> take) {
        var starts = new List<QuestStart>();
        foreach (int questId in questIds.Distinct()) {
            QuestError error = PrepareStart(questId, false, out QuestStart? start);
            if (start == null) {
                return error;
            }
            starts.Add(start);
        }
        List<Item> acceptItems = starts.SelectMany(start => start.AcceptItems).ToList();
        if (acceptItems.Count > 0 && !session.Item.Inventory.CanAdd(acceptItems)) {
            return QuestError.s_quest_error_inventory_full;
        }
        return StoreStarts(starts, take);
    }

    // A start that was checked and is not stored yet. Held: the quest started again, null for a new one.
    private sealed record QuestStart(QuestMetadata Metadata, Quest? Held, List<Item> AcceptItems, long OwnerId, int CompletionCount, long AcceptTime) {
        // The started quest, once written.
        public Quest? Quest { get; set; }
        public bool MapCounted { get; set; }
        // The accept item grant stored before the start's own (read only for a start that gives items).
        public (int CompletionCount, long GrantTime)? Granted { get; set; }
        // Puts the held quest back as it was.
        public Action? Restore { get; set; }
    }

    private QuestError PrepareStart(int questId, bool bypassRequirements, out QuestStart? start) {
        start = null;
        // A quest already held is started again only when it is completed and its repeat allows it (CanStartAgain),
        // or when it is an event quest held from another run of its term (HeldFromAnotherTerm).
        TryGetQuest(questId, out Quest? held);
        if (held != null && !CanStartAgain(held) && !HeldFromAnotherTerm(held)) {
            return QuestError.s_quest_error_accept_fail;
        }

        // Not even with bypassRequirements: the played client has no such quest.
        if (!session.QuestMetadata.TryGet(questId, out QuestMetadata? metadata) || !PlayedClientQuests.Known(metadata.Basic)) {
            return QuestError.s_quest_error_accept_fail;
        }

        if (!bypassRequirements && !CanStart(metadata)) {
            return QuestError.s_quest_error_accept_fail;
        }

        // An alliance mission only when it is in the list the client was sent (CQuestManager::vfunc_1).
        if (!bypassRequirements && !AllianceMissions.Listed(metadata, dailyMissions, weeklyMissions)) {
            return QuestError.s_quest_error_accept_fail;
        }

        // The quest's items must fit the bag: without them the quest could not be done. A forced start (a map
        // script's, a command's) is not refused: the items that do not fit go by mail.
        List<Item> acceptItems = [];
        foreach (QuestMetadataReward.Item acceptReward in metadata.AcceptReward.EssentialItem) {
            Item? reward = session.Field?.ItemDrop.CreateItem(acceptReward.Id, acceptReward.Rarity, acceptReward.Amount);
            if (reward == null) {
                logger.Error("Failed to create quest reward {RewardId}", acceptReward.Id);
                continue;
            }
            acceptItems.Add(reward);
        }
        // The job rows of the accept reward too (quest 50100720 has only those): the client loads one item list for
        // either reward and shows each row to the jobs its item recommends.
        acceptItems.AddRange(JobRewardItems(metadata.AcceptReward));
        // The accept items are given once per completion: an abandon keeps the count (or deletes a row never
        // completed, which this start creates again at 0), so the start after it gives none but
        // what the player lacks of an item the quest asks for. See AcceptRewardGiven.
        long ownerId = metadata.Basic.Account > 0 ? session.AccountId : session.CharacterId;
        int completionCount = held?.CompletionCount ?? 0;
        if (acceptItems.Count > 0 && AcceptRewardGiven(metadata, ownerId, completionCount)) {
            foreach (Item item in acceptItems) {
                item.Amount = QuestRules.MissingAcceptItem(metadata.Conditions, item.Id, item.Amount,
                    session.Item.Inventory.Find(item.Id).Sum(have => (long) have.Amount));
            }
            acceptItems.RemoveAll(item => item.Amount <= 0);
        }
        start = new QuestStart(metadata, held, acceptItems, ownerId, completionCount, DateTime.Now.ToEpochSeconds());
        return QuestError.none;
    }

    // Stores the starts with their accept items and what they use up, all of it or nothing, and tells the client.
    private QuestError StoreStarts(List<QuestStart> starts, IReadOnlyList<(long Uid, int Amount)>? take) {
        List<Item> acceptItems = starts.SelectMany(start => start.AcceptItems).ToList();
        StoredGift? acceptGift = null;
        bool stored;
        if (acceptItems.Count == 0 && take == null && starts.All(start => start.Held == null)) {
            // Without the account lock: a login may start many of these.
            using GameStorage.Request db = session.GameStorage.Context();
            stored = starts.All(start => WriteStart(db, start));
        } else {
            // The started rows, the grants of the accept items and the items' rows are stored together: none is there
            // without the others after a crash, so the items are given once. Not stored: a held quest stays completed,
            // nothing given. A held quest is changed, and changed back when it is not stored, under the account lock: a
            // session save of another thread writes it completed, or started with its items, never started without them.
            acceptGift = StoredGift.Store(session, acceptItems, take, alsoSave: db => starts.All(start => WriteStart(db, start)), undo: () => {
                foreach (QuestStart start in starts) {
                    start.Restore?.Invoke();
                }
            }, writeBack: db => starts.All(start => WriteStartBack(db, start)));
            stored = acceptGift != null;
        }
        if (!stored) {
            logger.Error("Failed to store the started quests {QuestIds}", string.Join(",", starts.Select(start => start.Metadata.Id)));
            return QuestError.s_quest_error_accept_fail;
        }
        foreach (QuestStart start in starts.Where(start => start.Held == null)) {
            Add(start.Quest!);
        }
        acceptGift?.Hand();
        foreach (QuestStart start in starts) {
            Started(start);
        }
        return QuestError.none;
    }

    // Writes the started quest's row (and the grant of its accept items) in db's transaction.
    private bool WriteStart(GameStorage.Request db, QuestStart start) {
        // The stored row of a held quest is reused: started again with fresh conditions, its completion count kept. The
        // client takes the Start packet as a new quest in place of the completed one. The times of the last completion
        // are kept beside the new ones for an abandon.
        Quest quest = start.Held ?? new Quest(start.Metadata);
        if (start.Held != null) {
            (long lastStartTime, long lastEndTime, bool track, QuestState state, long startTime, long endTime,
                SortedDictionary<int, Quest.Condition> conditions) = (quest.LastStartTime, quest.LastEndTime, quest.Track,
                quest.State, quest.StartTime, quest.EndTime, quest.Conditions);
            start.Restore = () => (quest.LastStartTime, quest.LastEndTime, quest.Track, quest.State, quest.StartTime,
                quest.EndTime, quest.Conditions) = (lastStartTime, lastEndTime, track, state, startTime, endTime, conditions);
            quest.LastStartTime = startTime;
            quest.LastEndTime = endTime;
            quest.EndTime = 0;
            quest.Conditions = new SortedDictionary<int, Quest.Condition>();
        }
        quest.Track = true;
        quest.State = QuestState.Started;
        quest.StartTime = start.AcceptTime;
        for (int i = 0; i < start.Metadata.Conditions.Length; i++) {
            quest.Conditions.Add(i, new Quest.Condition(start.Metadata.Conditions[i]));
        }
        QuestRules.CountLevelAtStart(quest.Conditions.Values, session.Player.Value.Character.Level);
        start.MapCounted = CountMapAtStart(quest);
        if (start.AcceptItems.Count > 0) {
            start.Granted = db.GetQuestAcceptReward(start.OwnerId, start.Metadata.Id);
            db.StageQuestAcceptReward(start.OwnerId, start.Metadata.Id, start.CompletionCount, start.AcceptTime);
        }
        if (start.Held != null) {
            start.Quest = quest;
            return db.SaveQuests(start.OwnerId, [quest]);
        }
        start.Quest = db.CreateQuest(start.OwnerId, quest);
        return start.Quest != null;
    }

    // For starts given up after their commit (a stack they use up left the bag before its take), Restore run: the held
    // quest's row as it was, a new quest's row deleted, and the grant of the accept items as before the start. Before,
    // the started row stayed, and the next login held the quest with its accept items never given.
    private static bool WriteStartBack(GameStorage.Request db, QuestStart start) {
        int questId = start.Metadata.Id;
        bool ownGrant = start.AcceptItems.Count > 0 && start.Granted == null;
        if (start.Granted is var (completionCount, grantTime)) {
            db.StageQuestAcceptReward(start.OwnerId, questId, completionCount, grantTime);
        }
        if (start.Held == null) {
            return db.DeleteQuest(start.OwnerId, questId, keepAcceptReward: !ownGrant);
        }
        return (!ownGrant || db.DeleteQuestAcceptRewards(start.OwnerId, id => id == questId)) && db.SaveQuests(start.OwnerId, [start.Held]);
    }

    // What a stored start counts, sends and brings with it.
    private void Started(QuestStart start) {
        Quest quest = start.Quest!;
        session.ConditionUpdate(ConditionType.quest_accept, codeLong: quest.Id);
        // Items, meso and worn items held before the quest count from its start, as the client shows them.
        CountHeld(quest, AnyHeld);
        session.Send(QuestPacket.Start(quest));
        OfferDispatch(quest, QuestDispatchType.MonologueAccept);
        if (quest.Metadata.SummonPortal != null) {
            SummonPortal(quest);
        }
        if (session.TableMetadata.FameTable.PickMethods.Any(method => method.ReloadOnAccept == quest.Id)) {
            LoadAllianceMissions();
        }
        DirectDispatch(quest, QuestDispatchType.DirectAccept);
        // A field mission (or stamp quest) the start's map count filled completes as the update filling it would:
        // no later update of that condition comes.
        if (start.MapCounted && (quest.Metadata.Basic.Type == QuestType.FieldMission || StampQuests().Contains(quest.Id)) && CanComplete(quest)) {
            CompleteAutomatic(quest);
        }
    }

    /// <summary>
    /// Updates all possible quests with the given condition type.
    /// </summary>
    /// <param name="type">Condition Type to update</param>
    /// <param name="counter">Condition value to progress by. Default is 1.</param>
    /// <param name="targetString">condition target parameter in string.</param>
    /// <param name="targetLong">condition target parameter in long.</param>
    /// <param name="codeString">condition code parameter in string.</param>
    /// <param name="codeLong">condition code parameter in long.</param>
    /// <param name="fieldMapId">the field a field mission counts in, when it is not the character's map now (0: that map).</param>
    public void Update(ConditionType type, long counter = 1, string targetString = "", long targetLong = 0, string codeString = "", long codeLong = 0, int fieldMapId = 0) {
        IEnumerable<Quest> quests = QuestRules.UpdateCandidates(characterValues.Values.Concat(accountValues.Values), type);
        int mapId = fieldMapId != 0 ? fieldMapId : session.Player.Value.Character.MapId;
        foreach (Quest quest in quests) {
            if (!FieldMissionCounts(quest, mapId, fieldMapId)) {
                continue;
            }

            if (quest.Metadata.Basic.Type == QuestType.MentoringMission && quest.Metadata.Mentoring != null) {
                // if the required opening day hasn't passed yet, skip
                if ((DateTime.Now - quest.StartTime.FromEpochSeconds()).TotalDays < quest.Metadata.Mentoring.OpeningDay) {
                    continue;
                }
            }

            foreach (Quest.Condition condition in quest.Conditions.Values.Where(condition => condition.Metadata.Type == type)) {
                // Already meets the requirement and does not need to be updated
                if (condition.Counter >= condition.Metadata.Value) {
                    continue;
                }

                if (!condition.Metadata.Check(session, targetString, targetLong, codeString, codeLong)) {
                    continue;
                }

                if (type is ConditionType.interior_point && !InteriorPointRules.Advances(condition.Counter, counter)) {
                    continue;
                }

                int previousCounter = condition.Counter;
                // set_mastery_grade reports the grade reached, so it keeps the highest as the trophies do (no KR
                // quest has it; the trophies 23100330-23100337 do). level reports the level reached (every KR quest
                // that has it asks for 1 with the level as its target).
                long counted = type switch {
                    ConditionType.interior_point => InteriorPointRules.Counter(condition.Counter, counter),
                    ConditionType.set_mastery_grade or ConditionType.adventure_level or ConditionType.level => Math.Max(condition.Counter, counter),
                    _ => condition.Counter + counter,
                };
                condition.Counter = (int) Math.Min(condition.Metadata.Value, counted);

                // Only send update every 5 increments for throttleStates
                if (throttleStates.Contains(type)) {
                    if (condition.Counter / 5 > previousCounter / 5 || condition.Counter == condition.Metadata.Value) {
                        session.Send(QuestPacket.Update(quest));
                    }
                } else {
                    session.Send(QuestPacket.Update(quest));
                }

                if ((quest.Metadata.Basic.Type == QuestType.FieldMission || StampQuests().Contains(quest.Id)) && CanComplete(quest)) {
                    CompleteAutomatic(quest);
                }
            }
        }
    }

    // A field mission counts only where the client tracks it (CFieldQuest::GetTrackingState, FUN_140744b90): the first
    // progress map or a field whose outdoor parent it is; the client reads no exploreType there. Without the parent
    // table (an older ingest) the return maps stand in for the indoor parents. Any other quest counts.
    private bool FieldMissionCounts(Quest quest, int mapId, int fieldMapId) {
        IReadOnlyDictionary<int, int>? indoorParents = session.TableMetadata.FieldMetaTable.IndoorParents;
        if (quest.Metadata.Basic is not { Type: QuestType.FieldMission, ProgressMaps: not null } || session.Field is null
            || QuestRules.FieldMissionTracked(quest.Metadata.Basic.ProgressMaps, mapId, indoorParents)) {
            return true;
        }
        // A count for a field the character has left (fieldMapId) is that field's only: the exploreType and the return
        // maps below are the current field's.
        if (indoorParents != null || fieldMapId != 0) {
            return false;
        }
        return session.Field.Metadata.Property.ExploreType switch {
            1 or 0 when !quest.Metadata.Basic.ProgressMaps.Contains(mapId) => false,
            2 when !quest.Metadata.Basic.ProgressMaps.Any(x => session.Player.Value.Character.ReturnMaps.Contains(x)) => false,
            _ => true,
        };
    }

    // The counter of each condition of a type in the player's quests, with the quest's state and completions, for
    // PutBack.
    public Dictionary<(int Quest, int Condition), (int Counter, QuestState State, int Completions)> Mark(ConditionType type) {
        var mark = new Dictionary<(int Quest, int Condition), (int Counter, QuestState State, int Completions)>();
        foreach (Quest quest in characterValues.Values.Concat(accountValues.Values)) {
            foreach ((int key, Quest.Condition condition) in quest.Conditions) {
                if (condition.Metadata.Type == type) {
                    mark[(quest.Id, key)] = (condition.Counter, quest.State, quest.CompletionCount);
                }
            }
        }
        return mark;
    }

    // Puts the conditions of a type back to a Mark. A quest completed, started or abandoned since is left as it is.
    public void PutBack(ConditionType type, IReadOnlyDictionary<(int Quest, int Condition), (int Counter, QuestState State, int Completions)> mark) {
        foreach (Quest quest in characterValues.Values.Concat(accountValues.Values)) {
            bool changed = false;
            foreach ((int key, Quest.Condition condition) in quest.Conditions) {
                if (condition.Metadata.Type != type || !mark.TryGetValue((quest.Id, key), out var before)
                    || before.State != quest.State || before.Completions != quest.CompletionCount || condition.Counter == before.Counter) {
                    continue;
                }
                condition.Counter = before.Counter;
                changed = true;
            }
            if (changed) {
                session.Send(QuestPacket.Update(quest));
            }
        }
    }

    // Quest sub-type 28: the player used the quest action on another player. Each user_find condition of the
    // started quest that is not full yet and that the found player meets goes up by one.
    public bool UpdateUserFind(int questId, in QuestRules.FoundUser user) {
        if (!TryGetQuest(questId, out Quest? quest) || quest.State != QuestState.Started || !PlayedClientQuests.Known(quest.Metadata.Basic)) {
            return false;
        }

        bool changed = false;
        foreach (Quest.Condition condition in quest.Conditions.Values) {
            if (condition.Metadata.Type != ConditionType.user_find || condition.Counter >= condition.Metadata.Value) {
                continue;
            }
            if (!QuestRules.MatchesUserFind(condition.Metadata.Target?.Strings, user)) {
                continue;
            }

            condition.Counter++;
            changed = true;
        }

        if (changed) {
            session.Send(QuestPacket.Update(quest));
        }
        return changed;
    }

    /// <summary>
    /// Checks if player can start a quest.
    /// </summary>
    /// <param name="metadata">Metadata of the quest.</param>
    public bool CanStart(QuestMetadata metadata) => CanStart(metadata, true);

    // unrequireGroup: false leaves out the unrequireGroup test, as the client's CanAcceptQuest does with its flag 1 for
    // the picked quest of an unrequired group (questdata.cpp:520, 532).
    private bool CanStart(QuestMetadata metadata, bool unrequireGroup) {
        if (metadata.Basic.Disabled || !PlayedClientQuests.Known(metadata.Basic)) {
            return false;
        }

        // Client: CQuestCommon (questdata.cpp:358-363, :1585) offers an eventTag quest only while the term tag of that
        // name is registered and active (TermTagContext::IsActiveAt), not on a QuestTag game event (that one fills
        // the client's event quest list, gameevent.cpp:1255). The global client has no term tags and does ask the
        // event (Term).
        if (metadata.Basic.EventTag != string.Empty && !StampQuests().Contains(metadata.Id) &&
            (Term(metadata.Basic.EventTag) is not { } term || !TermTagState.Running(term, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))) {
            return false;
        }

        QuestMetadataRequire require = metadata.Require;
        if (require.Level > 0 && require.Level > session.Player.Value.Character.Level) {
            return false;
        }

        if (require.MaxLevel > 0 && require.MaxLevel < session.Player.Value.Character.Level) {
            return false;
        }

        if (require.Job.Length > 0 && !require.Job.Contains(session.Player.Value.Character.Job.Code())) {
            return false;
        }

        if (require.GearScore > session.Stats.Values.GearScore) {
            return false;
        }

        IDictionary<AllianceType, int> famePoints = session.Player.Value.Unlock.FamePoints;
        if (!QuestRules.MeetsGrades(require,
                alliance => FameLogRules.Grade(session.TableMetadata.FameTable, alliance, famePoints.GetValueOrDefault(alliance)),
                type => session.Mastery.GetLevel(type))) {
            return false;
        }

        if (require.Achievement > 0) {
            session.Achievement.TryGetAchievement(require.Achievement, out Achievement? required);
            if (!QuestRules.AchievementCleared(required, require.AchievementGrade)) {
                return false;
            }
        }

        // The client tests an unrequired achievement only with a grade (questdata.cpp:548).
        (int unrequiredId, int unrequiredGrade) = require.UnrequiredAchievement;
        if (unrequiredId != 0 && unrequiredGrade != 0) {
            session.Achievement.TryGetAchievement(unrequiredId, out Achievement? unrequired);
            if (QuestRules.AchievementCleared(unrequired, unrequiredGrade)) {
                return false;
            }
        }

        if (require.Quest.Length > 0) {
            foreach (int questId in require.Quest) {
                if (!TryGetQuest(questId, out Quest? requiredQuest) || requiredQuest.State != QuestState.Completed) {
                    return false;
                }
            }
        }

        // The requires below gate accepting only: a quest already held stays held when one stops holding later (the
        // guild's quest npc changes level, the player leaves the guild, the day rolls over), as the client keeps it.
        // progressQuest and unrequire (questdata.cpp:501-517): the client's IsQuestActive is state 1 (started) and
        // IsQuestRewarded state 2 (completed).
        if (require.ProgressQuest != null && require.ProgressQuest.Any(questId => questId != 0 && !HasState(questId, QuestState.Started))) {
            return false;
        }

        if (require.Unrequire != null && require.Unrequire.Any(questId => questId != 0
                && (HasState(questId, QuestState.Started) || HasState(questId, QuestState.Completed)))) {
            return false;
        }

        if (!QuestRules.MeetsGuildNpcLevel(require.GuildNpcLevel, session.Guild.Guild != null, session.Guild.NpcLevel(GuildNpcType.Quest))) {
            return false;
        }

        if (!QuestRules.MeetsSubJob(require.SubJob, session.Player.Value.Character.Job)) {
            return false;
        }

        Guild? guild = session.Guild.Guild;
        int guildLevel = require.GuildLevel <= 0 || guild == null ? 0
            : GuildRules.PropertyAt(session.TableMetadata.GuildTable.Properties, guild.Experience)?.Level ?? 1;
        if (!QuestRules.MeetsGuildLevel(require.GuildLevel, guild != null, guildLevel)) {
            return false;
        }

        if (!QuestRules.MeetsMentoring(require.Mentor, require.Mentee, (int) session.Player.Value.Character.MentorRole)) {
            return false;
        }

        if (!QuestRules.MeetsVip(require.Vip, session.Player.Value.Account.PremiumTime, DateTimeOffset.UtcNow.ToUnixTimeSeconds())) {
            return false;
        }

        if (require.Equipment != null) {
            var equips = session.Item.Equips;
            if (!QuestRules.WearsAny(require.Equipment, equips.Gear.Values.Concat(equips.Outfit.Values).Concat(equips.Outfit2.Values).Select(item => item.Id))) {
                return false;
            }
        }

        if (!QuestRules.OnWeekday(require.Weekdays, DateTime.Now)) {
            return false;
        }

        if (!QuestRules.GuildJoinWaitOver(metadata.Basic, GuildJoinTime(), DateTimeOffset.UtcNow.ToUnixTimeSeconds())) {
            return false;
        }

        if (!MeetsDungeonRequires(require)) {
            return false;
        }

        if (require.GroupId != 0 && !GroupPicks(require.GroupId, DateTime.Now).Contains(metadata.Id)) {
            return false;
        }

        if (unrequireGroup && require.UnrequireGroup != null && !UnrequiredGroupsFree(require.UnrequireGroup, DateTime.Now)) {
            return false;
        }

        return require.SelectableQuest.Length <= 0 || SelectableQuests(require.SelectableQuest);
    }

    // The dungeon requires (CanAcceptQuest, questdata.cpp:588-607). The clear count is the record's TotalClears, the
    // value the client reads (DungeonRecordManagerCli::GetRoomValue5c, dungeonrecordcli.cpp:597, the m_5c the record
    // packet carries in TotalClears' place; no record reads 0). The enter state is the one FieldEntrancePacket sends
    // (CMyCharacter::GetDungeonEnterState, notifydebugstate.cpp:257; a room not sent reads 0).
    private bool MeetsDungeonRequires(QuestMetadataRequire require) {
        if (require.Dungeon != 0 && DungeonClears(require.Dungeon) < 1) {
            return false;
        }
        if (require.UnrequireDungeon != 0 && DungeonClears(require.UnrequireDungeon) != 0) {
            return false;
        }
        if (require.EnterDungeon != 0 && session.Player.Value.Character.DungeonEnterLimits.TryGetValue(require.EnterDungeon, out DungeonEnterLimit limit)
                && (byte) limit >= 10) {
            return false;
        }
        if (require.DungeonBeginner != null && require.DungeonBeginner.Length > 0 && require.DungeonBeginner.All(session.Dungeon.CanClaimHelperReward)) {
            return false;
        }
        return true;
    }

    // The player's guild join time (CGuildMember fc8, the JoinTime GuildMember writes), 0 out of a guild as the
    // client's vfunc_o10_12 reads it (questmanager_2.cpp:476).
    private long GuildJoinTime() =>
        session.Guild?.Guild is { } guild && guild.Members.TryGetValue(session.CharacterId, out GuildMember? member) ? member.JoinTime : 0;

    private int DungeonClears(int dungeonId) =>
        session.Dungeon.Records.TryGetValue(dungeonId, out DungeonRecord? record) ? record.TotalClears : 0;

    private bool HasState(int questId, QuestState state) => TryGetQuest(questId, out Quest? quest) && quest.State == state;

    // CQuestManager::CanEnterSkyFortress (questmanager_2.cpp:1723), the server's part: the quest the sky fortress
    // season (1) requires is rewarded (IsQuestRewarded, state 2), the player is not on the target field already, and
    // off the home field 62000000 the player is not dead (FUN_1409312f0, accountsessionstate.cpp:971: the local PC is
    // not dead). A table stored before the seasons were read has none: the constant then names the same quest
    // (91000013 in KR). Chosen here: FUN_1409312f0's session flags (the client's own load state) are left to it.
    public bool CanEnterSkyFortress(int mapId) {
        FameTable fame = session.TableMetadata.FameTable;
        int questId = fame.SeasonRequireQuests == null ? session.ServerTableMetadata.ConstantsTable.FameContentsRequireQuestID : fame.SeasonRequireQuest(1);
        return HasState(questId, QuestState.Completed) && session.Field?.MapId != mapId
            && (session.Field?.MapId == Constant.DefaultHomeMapId || !session.Player.IsDead);
    }

    // CQuestManager::FUN_1416d0800 (questmanager_2.cpp:1706): the alliance of the first quest in progress among the
    // field quests of the field (QuestDataTable::FUN_14074d360, by the quest's first progress map); 0 when none. A
    // quest the played client has no row of (NotInPlayedClient) is not in its table, so it decides nothing.
    // Chosen here: the server takes the held quests in id order.
    public AllianceType FieldQuestAlliance(int mapId) {
        foreach (Quest quest in characterValues.Values.Concat(accountValues.Values).OrderBy(quest => quest.Id)) {
            QuestMetadataBasic basic = quest.Metadata.Basic;
            if (!PlayedClientQuests.Known(basic) || quest.State != QuestState.Started || basic.Type != QuestType.FieldQuest || basic.ProgressMaps is not { Length: > 0 } maps || maps[0] != mapId) {
                continue;
            }
            return basic.Alliance;
        }
        return AllianceType.AnyFaction;
    }

    // The sky fortress mission attacks made today (Quest 0x0F): 0 once a daily reset has passed since the count was
    // stored.
    public int MissionAttackCount() {
        Character character = session.Player.Value.Character;
        return PetFusionRules.DailyCount(character.MissionAttackCount, character.MissionAttackTime, PetFusionRules.LastResetTime());
    }

    // CQuestManager::SendQuestMode15 (questmanager_2.cpp:1766) checks, in its order: the move to the field is allowed
    // (CanEnterSkyFortress), a field quest of the field with an alliance is in progress, and fewer than
    // FameContentsMissionAttackCount attacks were made today.
    public bool CanMissionAttack(int mapId) {
        return CanEnterSkyFortress(mapId)
            && FieldQuestAlliance(mapId) != AllianceType.AnyFaction
            && MissionAttackCount() < session.ServerTableMetadata.ConstantsTable.FameContentsMissionAttackCount;
    }

    // One more attack today, after the move is prepared, and the trophy condition mission_attack_system: the trophy
    // 22500041's description (achievedescription.xml manualDesc) counts the uses of the sky fortress sortie system.
    public void CountMissionAttack() {
        Character character = session.Player.Value.Character;
        character.MissionAttackCount = MissionAttackCount() + 1;
        character.MissionAttackTime = DateTime.Now.ToEpochSeconds();
        session.ConditionUpdate(ConditionType.mission_attack_system);
    }

    // The daily reset of the attacks: 0x10B clears the client's count (ResetRefreshCount, questmanager_2.cpp:766).
    // now is the time of the reset; it runs on the session's queue, where the attack requests are counted. A reset that
    // fires before its midnight waits for it, as ResetDailyQuests does: cleared at once, the old day would allow a
    // second set of attacks. Chosen here: 0x10B is sent at the daily reset (the client also opens its daily mission
    // window on it); attacks already counted on the new day (stored at or after its midnight) are kept.
    public void ResetMissionAttacks(DateTime now) {
        DateTime day = AllianceMissions.ResetPeriodStart(2, 0, now);
        if (now < day) {
            // At midnight, on the player's field as the reset itself (RunAsPlayer), not on the session's queue beside
            // the quest handlers.
            session.Scheduler.Schedule(() => session.RunAsPlayer(() => ResetMissionAttacks(day)), day - now);
            return;
        }
        Character character = session.Player.Value.Character;
        long dayStart = new DateTimeOffset(day).ToUnixTimeSeconds();
        if (character.MissionAttackTime < dayStart) {
            character.MissionAttackCount = 0;
            character.MissionAttackTime = dayStart;
        }
        session.Send(QuestPacket.DailyReset());
    }

    // The quests of a group the client accepts now (QuestGroupPick): the pick over the group's quests in id order,
    // seeded by the first one's repeat.
    public List<int> GroupPicks(int groupId, DateTime now) {
        IReadOnlyList<int> ids = session.QuestMetadata.GetGroup(groupId);
        if (ids.Count == 0 || !session.QuestMetadata.TryGet(ids[0], out QuestMetadata? first)) {
            return [];
        }
        return QuestGroupPick.Pick(ids, first.Basic.Repeat, groupId, now);
    }

    // unrequireGroup (CanAcceptQuest, questdata.cpp:520): no picked quest of the groups is in progress, and none is
    // completed unless it could be accepted again now: the client asks vfunc_o10_21(picked, 0, 1) (questdata.cpp:323),
    // every require of the picked quest but its own unrequireGroup, its group pick, weekday and term, then its state
    // and repeat. Here CanStart without unrequireGroup, and CanStartAgain or HeldFromAnotherTerm for the repeat.
    private bool UnrequiredGroupsFree(IEnumerable<int> groupIds, DateTime now) {
        foreach (int groupId in groupIds) {
            foreach (int questId in GroupPicks(groupId, now)) {
                if (!TryGetQuest(questId, out Quest? quest)) {
                    continue;
                }
                if (quest.State == QuestState.Started) {
                    return false;
                }
                if (quest.State == QuestState.Completed
                    && (!(CanStartAgain(quest) || HeldFromAnotherTerm(quest)) || !CanStart(quest.Metadata, false))) {
                    return false;
                }
            }
        }
        return true;
    }

    // The client accepts a field mission only on its first progress map or a field whose outdoor parent that map is
    // (CQuestManager::vfunc_1, questmanager_2.cpp:560-569; no progress map refuses it). Without a field or without the
    // parent table (an ingest older than it) the server cannot tell, and accepts as before.
    public static bool FieldMissionAcceptable(int[] progressMaps, int? mapId, IReadOnlyDictionary<int, int>? indoorParents) {
        if (mapId is not int map || indoorParents == null) {
            return true;
        }
        return QuestRules.FieldMissionTracked(progressMaps, map, indoorParents);
    }

    /// <summary>
    /// Finds if any of the quests in the list are completed.
    /// </summary>
    /// <returns>Returns true if at least one quest has been completed by the player.</returns>
    private bool SelectableQuests(IEnumerable<int> questIds) {
        foreach (int questId in questIds) {
            if (TryGetQuest(questId, out Quest? quest) && quest.State == QuestState.Completed) {
                return true;
            }
        }

        return false;
    }

    // Whether a start of the quest at this completion count already gave its accept reward items (the stored grant,
    // Model.QuestAcceptReward). The client's abandon (UIQuestDialog::GiveUpQuest, uiquestdialog.cpp:1792-1830) only
    // warns that the quest's progress resets (s_quest_giveup_warning) and sends Quest 6; no client text says the
    // accept items are taken back or given again, and taking them back cannot undo a sale or a trade. So the items go
    // once per completion: a repeat after a completion (a higher count) gives them again, an abandon does not. A daily
    // or weekly quest gives them again on its next day or week, also when it was not completed. An
    // event quest gives them again in another run of its term, which the client offers the quest again in
    // (HeldFromAnotherTerm); the term's row reset (GameEventUserValue) also sets the count back to 0.
    private bool AcceptRewardGiven(QuestMetadata metadata, long ownerId, int completionCount) {
        (int CompletionCount, long GrantTime)? grant;
        using (GameStorage.Request db = session.GameStorage.Context()) {
            grant = db.GetQuestAcceptReward(ownerId, metadata.Id);
        }
        TermTagTable.Entry? term = null;
        string tag = metadata.Basic.EventTag;
        if (!string.IsNullOrEmpty(tag) && !StampQuests().Contains(metadata.Id)) {
            term = Term(tag);
        }
        return QuestRules.AcceptRewardGiven(grant, completionCount, term, metadata.Basic.Repeat,
            metadata.Basic.ResetWeekday, DateTime.Now);
    }

    /// <summary>
    /// A completed quest whose repeat lets it be started again now (QuestRules.CanStartAgain). A guild quest too: the
    /// client repeats it by the same rule (vfunc_o10_21, questdata.cpp:376-395) and adds only the wait after joining
    /// the guild (CanStart, QuestRules.GuildJoinWaitOver). Before, a completed guild daily or weekly never started again.
    /// </summary>
    public static bool CanStartAgain(Quest quest) {
        return quest.State == QuestState.Completed
               && QuestRules.CanStartAgain(quest.Metadata.Basic.Repeat, quest.Metadata.Basic.ResetWeekday, quest.StartTime, DateTime.Now);
    }

    // An event quest held (in progress or completed) from outside the running run of its term: the client offers it
    // again whatever its state and repeat (CQuestManagerCommon::vfunc_o10_21 returns 1 when the held start time is
    // not within the term, questdata.cpp:366-369, before it looks at the state), once per run of the term.
    public bool HeldFromAnotherTerm(Quest quest) {
        string tag = quest.Metadata.Basic.EventTag;
        if (string.IsNullOrEmpty(tag) || quest.StartTime == 0 || StampQuests().Contains(quest.Id)) {
            return false;
        }
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return Term(tag) is { } term && TermTagState.Running(term, now) && !TermTagState.Running(term, quest.StartTime);
    }

    // QuestRules.IsExpired with the quest's term: the channel's term tag of its event tag (CQuestCommon::GetEndTime,
    // questdata.cpp:274). A stamp quest is started without one (CanStart), so its tag sets no end.
    // slack: seconds the server's clock may be behind the client's (see Expired).
    public bool IsExpired(Quest quest, long slack = 0) {
        QuestMetadataBasic basic = quest.Metadata.Basic;
        if (!string.IsNullOrEmpty(basic.EventTag) && StampQuests().Contains(quest.Id)) {
            basic = basic with { EventTag = string.Empty };
        }
        (long, long)? term = null;
        if (!string.IsNullOrEmpty(basic.EventTag)) {
            if (Term(basic.EventTag) is { } entry) {
                term = (entry.Start, entry.End);
            }
        }
        return QuestRules.IsExpired(basic, quest.StartTime, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + slack, term);
    }

    // The term tag of this name on this channel (the TermTag table's row, or the GM's start or end of it).
    // The global client has no term tags: its term is the running QuestTag game event of the tag, whose end it tests and
    // whose start it does not (questdata.cpp:316, 529), so a held quest is never from another term there.
    private TermTagTable.Entry? Term(string tag) {
        if (!ClientVersion.IsGms2) {
            return session.TermTags.Find(session.ServerTableMetadata.TermTagTable, tag);
        }
        GameEvent? gameEvent = session.FindEvent(GameEventType.QuestTag)
            .FirstOrDefault(entry => entry.Metadata.Data is QuestTag questTag && questTag.Tag == tag);
        return gameEvent == null ? null : new TermTagTable.Entry(gameEvent.Id, tag, 0, gameEvent.EndTime);
    }

    // Whether the Maple guide window can offer the move of this learning row (Quest 16, QuestRules.GuideOffered).
    // The chapter's quests are those the played client has, in id order as its chapter list (QuestDataTable
    // m_chapter, questdata.cpp:2415). A quest with exceptChapterClear does not count toward a complete chapter
    // (CQuestManager::AreGroupQuestsComplete, questmanager_2.cpp:1249); it still counts as a held quest of the chapter
    // (HasQuestInGroup) and as the chapter's first quest.
    public bool GuideOffered(int rowId) {
        IReadOnlyDictionary<int, LearningQuestTable.Entry> rows = session.TableMetadata.LearningQuestTable.Entries;
        if (!rows.TryGetValue(rowId, out LearningQuestTable.Entry? row) ||
            !session.QuestMetadata.TryGet(row.QuestId, out QuestMetadata? required)) {
            return false;
        }

        int chapter = required.Basic.ChapterId;
        List<QuestMetadata> chapterQuests = session.QuestMetadata.GetQuestsByChapter(chapter)
            .Where(metadata => PlayedClientQuests.Known(metadata.Basic))
            .OrderBy(metadata => metadata.Id)
            .ToList();
        bool chapterComplete = chapterQuests.All(metadata => metadata.Basic.ExceptChapterClear ||
            TryGetQuest(metadata.Id, out Quest? held) && held.State == QuestState.Completed);
        int firstRow = rows.Where(entry => session.QuestMetadata.TryGet(entry.Value.QuestId, out QuestMetadata? metadata) && metadata.Basic.ChapterId == chapter)
            .Min(entry => entry.Key);

        bool reqQuestHeld = TryGetQuest(row.QuestId, out Quest? quest) && quest.State is QuestState.Started or QuestState.Completed;
        return QuestRules.GuideOffered(true, reqQuestHeld, !reqQuestHeld && CanStart(required), chapterComplete, rowId == firstRow,
            chapterQuests.Any(metadata => TryGetQuest(metadata.Id, out _)),
            chapterQuests.Count > 0 && CanStart(chapterQuests[0]));
    }

    public bool CanComplete(Quest quest) {
        return quest.State != QuestState.Completed && quest.Conditions
            .All(condition => condition.Value.Counter >= condition.Value.Metadata.Value);
    }

    // The running events whose quest lists a claim of this mode reads (0x1b, 0x1d).
    private IEnumerable<GameEventData> ClaimListEvents(byte mode) =>
        mode is QuestRules.EventClaimMode or QuestRules.MentoringClaimMode
            ? QuestRules.ClaimListEvents.SelectMany(type => session.FindEvent(type)).Select(gameEvent => gameEvent.Metadata.Data)
            : [];

    /// <summary>
    /// Quest 0x18, the claim button of the daily mission page and the level guide (and 0x1b, 0x1d, 0x27, the event,
    /// mentoring and wedding claims): completes the held quest when a page of that mode lists it and the client and
    /// the server agree it is due (QuestRules.RemoteClaimCheck), else says why.
    /// </summary>
    public QuestRules.RemoteClaim RemoteComplete(int questId, byte mode = QuestRules.RemoteCompleteMode) {
        TryGetQuest(questId, out Quest? quest);
        QuestRules.RemoteClaim claim = QuestRules.RemoteClaimCheck(session.QuestMetadata.TryGet(questId, out _), quest,
            quest != null && PlayedClientQuests.Known(quest.Metadata.Basic), quest != null && CanComplete(quest),
            quest == null || QuestRules.RemoteClaimListed(mode, questId, quest.Metadata.Basic.Type, ClaimListEvents(mode)));
        if (claim != QuestRules.RemoteClaim.Done) {
            return claim;
        }

        // The checks above leave Complete only the quest's items and the full inventory to refuse (it answers both itself).
        if (Complete(quest!)) {
            return QuestRules.RemoteClaim.Done;
        }
        return completeItemsMissing ? QuestRules.RemoteClaim.ItemsMissing : QuestRules.RemoteClaim.InventoryFull;
    }

    // The essentialJobItem rows of a reward that go to the character's job (QuestRules.IsRewardForJob); an unknown item
    // is not given, as the client shows none for it (questdata.cpp, FUN_140748050). On completion the quest reward
    // event's item rate raises these rows too: the client's check walks the job rows of the complete reward
    // (questmanager_1.cpp:361-371).
    private List<Item> JobRewardItems(QuestMetadataReward reward, QuestAdditionalReward? rewardEvent = null) {
        List<Item> items = [];
        JobCode job = session.Player.Value.Character.Job.Code();
        foreach (QuestMetadataReward.Item entry in reward.EssentialJobItem) {
            if (!session.ItemMetadata.TryGet(entry.Id, out ItemMetadata? metadata) || !QuestRules.IsRewardForJob(metadata.Limit.JobRecommends, job)) {
                continue;
            }

            Item? item = session.Field?.ItemDrop.CreateItem(entry.Id, entry.Rarity,
                (int) Math.Min(int.MaxValue, QuestRewardEventRules.Raise(entry.Amount, QuestRewardEventRules.ItemRate(rewardEvent, entry.Id))));
            if (item is null) {
                continue;
            }

            items.Add(item);
        }
        return items;
    }

    /// <summary>
    /// Gives the player the rewards for completing the quest.
    /// </summary>
    // The items of the quest's item_exist conditions are taken, each by its amount (QuestRules.ItemsTaken): in KMS2 the
    // stacks' ItemInventory packets come right before the quest's complete packet, for every item_exist quest completed.
    // They are taken in the completion's own store (StoredGift), so the quest is stored completed only with them taken,
    // and the slot they free counts for the reward. Not held in full by stacks that may be taken (locked and expired
    // ones are not): refused with the client's text, nothing taken or given, and the quest stays
    // started with its count as held. bypassConditions (a GM command, a trigger): what the bag holds of them is taken.
    // consume: bag stacks (uid, amount) the completion takes in place of the conditions (completion tickets); the
    // quest's items stay then.
    public bool Complete(Quest quest, bool bypassConditions = false, IReadOnlyList<(long Uid, int Amount)>? consume = null) {
        completeResetRefused = false;
        completeItemsMissing = false;
        // A quest the played client lacks is not completed (no reward, no packet), also not with bypassConditions.
        if (quest.State == QuestState.Completed || !PlayedClientQuests.Known(quest.Metadata.Basic)) {
            return false;
        }

        if (!bypassConditions && !quest.Conditions.All(condition => condition.Value.Counter >= condition.Value.Metadata.Value)) {
            return false;
        }

        List<(int ItemId, int Amount)> questItems = consume == null ? QuestRules.ItemsTaken(quest.Conditions.Values.Select(condition => condition.Metadata)) : [];
        IReadOnlyList<(long Uid, int Amount)>? take = consume ?? session.Item.Inventory.PlanQuestItems(questItems, partial: bypassConditions);
        if (take == null) {
            session.Item.Inventory.UpdateHeld(questItems.Select(item => item.ItemId));
            completeItemsMissing = true;
            session.Send(QuestPacket.Error(QuestError.s_quest_error_consume_fail));
            return false;
        }

        QuestMetadataReward reward = quest.Metadata.CompleteReward;
        // The quest reward event running for the quest's type and repeat type (GameEventQuestAdditionalReward).
        QuestAdditionalReward? rewardEvent = QuestRewardEventRules.Pick(
            session.FindEvent(GameEventType.QuestAdditionalReward).Select(gameEvent => gameEvent.Metadata),
            quest.Metadata.Basic.Type, quest.Metadata.Basic.Repeat);

        List<Item> rewards = [];
        foreach (QuestMetadataReward.Item entry in reward.EssentialItem) {
            Item? item = session.Field?.ItemDrop.CreateItem(entry.Id, entry.Rarity,
                (int) Math.Min(int.MaxValue, QuestRewardEventRules.Raise(entry.Amount, QuestRewardEventRules.ItemRate(rewardEvent, entry.Id))));
            if (item is null) {
                continue;
            }

            rewards.Add(item);
        }

        rewards.AddRange(JobRewardItems(reward, rewardEvent));

        // A guild quest's reward gets the bonus of the guild's quest npc level, as the reward line shows it.
        GuildTable.QuestRewardFactor? guildFactor = quest.Metadata.Basic.Type == QuestType.GuildQuest ? session.Guild.QuestRewardFactor() : null;

        // completeReward guildCoin: the guild coin item, as the check-in gives it.
        int guildCoinCount = guildFactor == null ? reward.GuildCoin : (int) GuildRules.QuestRewardBonus(reward.GuildCoin, guildFactor.GuildCoin);
        guildCoinCount = (int) Math.Min(int.MaxValue, QuestRewardEventRules.Raise(guildCoinCount, rewardEvent, QuestRewardEventRules.GuildCoin));
        // The player's guild coin rate (SpecialAttribute.GuildCoin) raises it after the event.
        guildCoinCount = KillRate.Apply(guildCoinCount, session.Player.Stats.Values[SpecialAttribute.GuildCoin].Multiplier());
        if (guildCoinCount > 0) {
            Item? guildCoin = session.Field?.ItemDrop.CreateItem(Constant.GuildCoinId, Constant.GuildCoinRarity, guildCoinCount);
            if (guildCoin != null) {
                rewards.Add(guildCoin);
            }
        }

        // The room the taken items leave counts, as the store below counts it. Chosen here: the KMS2 order (the items gone
        // first, the reward added after) fits it, but no completion with a full bag is known.
        Dictionary<long, int> takenAmounts = InventoryManager.MergeTake(take).ToDictionary(part => part.Uid, part => part.Amount);
        if (!session.Item.Inventory.TakesAll(rewards, takenAmounts) && !Constant.MailQuestItems) {
            session.Send(ItemInventoryPacket.Error(ItemInventoryError.s_err_inventory));
            return false;
        }

        // The meso the reward line shows: a guild quest's relativeMeso row at the player's level with the guild bonus,
        // else the fixed money.
        long? relativeMeso = reward.RelativeMeso != 0
            ? session.TableMetadata.RewardContentTable.RewardMeso(reward.RelativeMeso, session.Player.Value.Character.Level)
            : null;
        long meso = QuestMesoRules.Meso(reward.Meso, relativeMeso, session.ServerTableMetadata.ConstantsTable.QuestRewardMesoFactor(quest.Metadata.Basic.Type),
            quest.Metadata.Basic.Type == QuestType.GuildQuest ? guildFactor?.UserMeso : null);

        // The exp the reward line shows: the fixed exp or the relativeExp curve at the player's level, whichever is
        // larger, with the rank factor of field and alliance quests.
        QuestMetadataBasic basic = quest.Metadata.Basic;
        long exp = QuestExpRules.Exp(reward.Exp, session.Exp.TypeValue(reward.RelativeExp), basic.Type, basic.Rank, (int) basic.Alliance,
            Lua.SmallAllianceTables);
        if (guildFactor != null) {
            exp = GuildRules.QuestRewardBonus(exp, guildFactor.UserExp);
        }

        // The quest reward special effects held (type 7): more exp, meso or rue for a quest of their repeat type. Their
        // messages are sent once the completion is stored.
        List<SpecialEffectMetadata> specialEffects = session.Buffs.RollSpecialEffects(SpecialEffectRules.QuestReward,
            effect => SpecialEffectRules.QuestApplies(effect, basic.Repeat, exp, meso, reward.Rue));
        (long extraExp, long extraMeso, long extraRue) = SpecialEffectRules.QuestExtra(specialEffects, exp, meso, reward.Rue);

        // The quest reward event's share of the same exp and meso adds as well (the client's reward line raises the
        // exp and the meso it shows by the event rate, questmanager_1.cpp:342 and 354).
        long eventExp = QuestRewardEventRules.Raise(exp, rewardEvent, QuestRewardEventRules.Exp) - exp;
        meso = QuestRewardEventRules.Raise(meso, rewardEvent, QuestRewardEventRules.Meso);

        // The quest exp rate (special attribute) takes its share of the same exp as the type 7 extra: the two add, neither
        // is raised by the other.
        exp = QuestExpRules.StatBonus(exp, session.Player.Stats.Values[SpecialAttribute.QuestExp].Multiplier(), basic.StandardLevel,
            session.ServerTableMetadata.ConstantsTable.QuestRewardSAIgnoreLevel);

        long treva = QuestRewardEventRules.Raise(reward.Treva, rewardEvent, QuestRewardEventRules.Treva);
        long rue = QuestRewardEventRules.Raise(reward.Rue, rewardEvent, QuestRewardEventRules.Rue);

        // The order KMS2 sends: the quest's complete packet, the meso, the exp, the items, then what counts the quest.
        // The completed row and the rows of the reward items are stored together, before anything is paid (StoredGift):
        // a completion left to the next session save paid the rewards again after a crash or a failed save (the stored
        // quest was still open), and items written after it were lost by a crash or a failed write in between. Not
        // stored: nothing is paid and the quest stays open. The quest is marked, and opened again when it is not stored,
        // under the account lock like the wallet below: a session save waiting for the lock never writes it completed
        // with nothing paid.
        // The reward's mesos, treva and rue are stored with the row (the wallet is part of the same store): left to the
        // next session save, a crash in between kept the quest completed without them. They are added unsent there and
        // sent, with the meso quests and the token conditions, once the row is stored; not stored, they are taken back
        // before the account lock is let go, so no session save waiting for it writes them.
        // menteeCoin: the mentee token the mentoring page shows on the reward line (FUN_140762be0,
        // commonfiles/questmasktable.cpp:1000, no bonus); the currency caps it and counts get_mentee_token. While a
        // mentoring season runs it also counts against the mentee's daily coin cap, whose count is stored here too.
        long menteeCoin = QuestRewardEventRules.Raise(reward.MenteeCoin, rewardEvent, QuestRewardEventRules.MenteeCoin);
        MentoringManager.MenteeCoinGrant menteeGrant = session.Mentoring.PrepareMenteeCoin(menteeCoin);
        // The exp, the fame and the job the quest gives (the awakening's end quest) are stored with it as well: a quest
        // done once never gives them again. They go on top of the stored character (SaveProgress); the exp and the fame
        // come into memory at the commit, the levels, packets and conditions they bring follow below. The job in memory
        // changes only there (AdvanceJob), with its skill tree: a save in between by a session that ends would store the
        // old job, which the next login puts right (CatchUpProgress).
        // The server's rates (RatePlan) take the whole exp and the whole mesos; at 1x they are those amounts.
        RateSet serverRates = session.Rates;
        ExperienceManager.Gain expGain = session.Exp.Prepare(RateSet.Apply(exp + extraExp + eventExp, serverRates.QuestExp), QuestExpRules.Reason(basic.Type, basic.StandardLevel).Message(),
            QuestExpRules.PrestigeType(basic.Type, basic.Repeat, basic.GuideType), paysInLab: true);
        int fame = AllianceMissions.FameReward(quest.Metadata);
        Job? newJob = JobAdvancedBy(quest.Id);
        bool progressAdded = false;
        long ownerId = quest.Metadata.Basic.Account > 0 ? session.AccountId : session.CharacterId;
        (long Meso, long Meret, long GameMeret) addedMeso = default;
        CurrencyManager.Added addedTreva = default, addedRue = default, addedMentee = default;
        long menteeMentorId = 0;
        // The items and points of a chapter this quest ends are part of the same store.
        List<ChapterBookTable.Entry> chapters = ChaptersEnded(quest.Id);
        rewards.AddRange(ChapterItems(chapters));
        bool chapterPoints = chapters.Any(entry => entry.SkillPoints.Any() || entry.StatPoints > 0);
        bool pointsAdded = false;
        Action? reopen = null;
        bool completedMeanwhile = false;
        StoredGift? gift = StoredGift.Store(session, rewards, out completeResetRefused, take: take, alsoSave: db => {
                // Another thread (a field's completion beside the client's request) completed it before this store had
                // the lock.
                if (quest.State == QuestState.Completed) {
                    completedMeanwhile = true;
                    return false;
                }
                (long endTime, long lastStartTime, long lastEndTime, QuestState state, int completionCount) =
                    (quest.EndTime, quest.LastStartTime, quest.LastEndTime, quest.State, quest.CompletionCount);
                reopen = () => (quest.EndTime, quest.LastStartTime, quest.LastEndTime, quest.State, quest.CompletionCount) =
                    (endTime, lastStartTime, lastEndTime, state, completionCount);
                quest.EndTime = DateTime.Now.ToEpochSeconds();
                quest.LastStartTime = 0;
                quest.LastEndTime = 0;
                quest.State = QuestState.Completed;
                quest.CompletionCount++;
                addedMeso = session.Currency.AddUnsent(RateSet.Apply(meso + extraMeso, serverRates.Meso), 0, 0);
                addedTreva = session.Currency.AddUnsent(CurrencyType.Treva, treva);
                addedRue = session.Currency.AddUnsent(CurrencyType.Rue, rue + extraRue);
                if (!(session.Mentoring.WriteMenteeCoin(db, menteeGrant, true, out addedMentee, out menteeMentorId)
                      && db.SaveQuests(ownerId, [quest]) && db.SaveCurrency(session.Player)
                      && db.SaveProgress(session.Player, new ProgressGain(expGain.Exp, expGain.RestExp, basic.Alliance, fame, newJob)))) {
                    return false;
                }
                if (chapterPoints) {
                    AddChapterPoints(chapters, 1);
                    pointsAdded = true;
                    session.Config.Save(db);
                }
                db.AfterCommit(() => {
                    progressAdded = true;
                    session.Exp.AddUnsent(expGain);
                    AddFame(basic.Alliance, fame);
                });
                return true;
            }, undo: () => {
                reopen?.Invoke();
                if (progressAdded) {
                    progressAdded = false;
                    session.Exp.TakeBack(expGain);
                    AddFame(basic.Alliance, -fame);
                }
                session.Currency.TakeBackAdded(addedMeso);
                session.Currency.TakeBackAdded(addedTreva);
                session.Currency.TakeBackAdded(addedRue);
                session.Currency.TakeBackAdded(addedMentee);
                if (pointsAdded) {
                    AddChapterPoints(chapters, -1);
                    pointsAdded = false;
                }
            // The items are written before the quest: completed by another thread, they may be gone already (reopen is not
            // set then).
            }, refused: () => completedMeanwhile || reopen == null && quest.State == QuestState.Completed,
            // A quest item that left the bag between the commit and its take: the open quest, the exp, fame, job, day's
            // mentee coins and chapter points go back into the rows with the wallet.
            writeBack: db => session.Mentoring.TakeBackMenteeCoin(db, menteeGrant) && db.SaveQuests(ownerId, [quest])
                && db.SavePlayer(session.Player) && (!chapterPoints || session.Config.Save(db)));
        if (gift == null) {
            // A stack that left the bag while the quest was marked did not move its count, and the player gets the answer
            // of missing items.
            session.Item.Inventory.UpdateHeld(questItems.Select(item => item.ItemId));
            if (quest.State != QuestState.Completed && session.Item.Inventory.PlanQuestItems(questItems, partial: bypassConditions) == null) {
                completeItemsMissing = true;
                session.Send(QuestPacket.Error(QuestError.s_quest_error_consume_fail));
            }
            return false;
        }
        session.Send(QuestPacket.Complete(quest));
        OfferDispatch(quest, QuestDispatchType.MonologueComplete);
        session.AdventureProtect.Update();
        session.Buffs.NotifySpecialEffects(specialEffects);

        session.Currency.NotifyAdded(addedMeso);
        session.Exp.NotifyAdded(expGain);
        session.Currency.NotifyAdded(addedTreva);
        session.Currency.NotifyAdded(addedRue);

        session.Mentoring.MenteeCoinGiven(menteeGrant, addedMentee, menteeMentorId);

        // weddingExp: the wedding mission's intimacy, once for each partner who completes it.
        session.Marriage.AddWeddingMissionExp(reward.WeddingExp);

        if (fame > 0) {
            NotifyFame(basic.Alliance, fame);
        }

        gift.Hand();

        long guildExp = guildFactor != null ? GuildRules.QuestRewardBonus(reward.GuildExp, guildFactor.GuildExp) : reward.GuildExp;
        long guildFund = guildFactor != null ? GuildRules.QuestRewardBonus(reward.GuildFund, guildFactor.GuildFund) : reward.GuildFund;
        // The player's guild exp rate (SpecialAttribute.GuildExp) raises the exp after the quest reward event; the fund
        // is unchanged. World adds a running GuildExp game event's share to what arrives.
        long raisedGuildExp = KillRate.Apply(QuestRewardEventRules.Raise(guildExp, rewardEvent, QuestRewardEventRules.GuildExp),
            session.Player.Stats.Values[SpecialAttribute.GuildExp].Multiplier());
        session.Guild.AddExpFund(raisedGuildExp, QuestRewardEventRules.Raise(guildFund, rewardEvent, QuestRewardEventRules.GuildFund));
        // A guild daily or weekly quest is worth its contribution row to the member.
        string? contributionKind = GuildRules.QuestContributionKind(quest.Metadata.Basic.Type, quest.Metadata.Basic.Repeat);
        if (contributionKind != null) {
            session.Guild.AddContribution(contributionKind);
        }

        int missionPoints = MissionPointRules.PointsCounted(reward.MissionPoint);
        if (missionPoints > 0) {
            session.ConditionUpdate(ConditionType.mission_point, counter: missionPoints);
        }
        session.ConditionUpdate(ConditionType.quest_clear_by_chapter, codeLong: quest.Metadata.Basic.ChapterId);
        session.ConditionUpdate(ConditionType.quest, codeLong: quest.Metadata.Id);
        session.ConditionUpdate(ConditionType.quest_clear, codeLong: quest.Metadata.Id);
        // quest_revise_achieve (trophies 22210017, 22300102): completing a quest of the condition's code adds 1, as
        // KMS2 sends right after the quest's complete packet.
        session.ConditionUpdate(ConditionType.quest_revise_achieve, codeLong: quest.Metadata.Id);
        if (QuestRules.CountsAsDaily(quest.Metadata.Basic)) {
            session.ConditionUpdate(ConditionType.quest_daily, codeLong: quest.Metadata.Id);
        }
        if (QuestRules.CountsAsRepeat(quest.Metadata.Basic)) {
            session.ConditionUpdate(ConditionType.repeat_quest_clear, codeLong: quest.Metadata.Id);
        }
        if (QuestRules.CountsAsGuide(quest.Metadata.Basic)) {
            session.ConditionUpdate(ConditionType.quest_guide);
        }
        if (quest.Metadata.Basic.Type == QuestType.FieldMission) {
            session.ConditionUpdate(ConditionType.field_mission, codeLong: quest.Metadata.Id);
        }
        if (QuestRules.CountsAsAllianceMission(quest.Metadata.Basic)) {
            session.ConditionUpdate(ConditionType.quest_alliance, codeLong: (long) quest.Metadata.Basic.Alliance);
        }
        if (QuestRules.AllianceRankLetter(quest.Metadata.Basic) is { } rankLetter) {
            session.ConditionUpdate(ConditionType.quest_alliance_by_grade, codeString: rankLetter,
                targetLong: (long) quest.Metadata.Basic.Alliance);
        }
        if (QuestRules.CountsAsAllianceFieldMission(quest.Metadata.Basic)) {
            session.ConditionUpdate(ConditionType.quest_field, codeLong: (long) quest.Metadata.Basic.Alliance);
        }

        if (newJob != null) {
            AdvanceJob(newJob.Value);
        }
        SendChapterPoints(chapters);
        // The quest that opens the alliance missions (the methods' reloadOnComplete) makes the lists again.
        if (session.TableMetadata.FameTable.PickMethods.Any(method => method.ReloadOnComplete == quest.Id)) {
            LoadAllianceMissions();
        }
        // The field quests' required quest (91000015, the end of the level 50 field chain) completed: the day's field
        // quest is granted now, not at the next login.
        GrantFieldQuest(DateTime.Now);
        DirectDispatch(quest, QuestDispatchType.DirectComplete);
        // What the quest counted (trophies, quests, prestige) is stored by the next save, and a quest done once is not
        // done again: that save comes soon.
        if (basic.Repeat == 0) {
            session.SaveSoon();
        }
        return true;
    }

    /// <summary>
    /// Sends the day's and the week's alliance missions (Quest 0x1F and 0x20), at login and when the quest that opens
    /// them is completed. The held missions stay. A period the reset already started is kept.
    /// </summary>
    public void LoadAllianceMissions() {
        DateTime now = DateTime.Now;
        DateTime daily = AllianceMissions.PeriodStart(2, 0, now);
        DateTime weekly = AllianceMissions.PeriodStart(3, MissionWeekday(), now);
        SendAllianceMissions(2, daily > dailyMissionsStart ? daily : dailyMissionsStart, false);
        SendAllianceMissions(3, weekly > weeklyMissionsStart ? weekly : weeklyMissionsStart, false);
    }

    /// <summary>
    /// At the daily reset (on the session's own queue, GameSession.DailyReset): a list whose period ended is picked
    /// again, and the held missions of that repeat that are not completed are dropped, on the client by the list's
    /// drop flag (RemoveQuestsByTypeAndState). A list whose period goes on is sent again as it is. The period is the
    /// one the reset starts (AllianceMissions.ResetPeriodStart), so a reset a moment before midnight still starts it.
    /// </summary>
    public void ResetAllianceMissions(DateTime now) {
        DateTime daily = AllianceMissions.ResetPeriodStart(2, 0, now);
        DateTime weekly = AllianceMissions.ResetPeriodStart(3, MissionWeekday(), now);
        SendAllianceMissions(2, daily, daily != dailyMissionsStart);
        SendAllianceMissions(3, weekly, weekly != weeklyMissionsStart);
    }

    private void SendAllianceMissions(int repeat, DateTime start, bool drop) {
        if (drop) {
            DropMissions(repeat, start);
        }

        // Each mission of the repeat: held when started in the period (completed or not), else eligible when the
        // player can start it (AllianceMissions.Pick).
        long startSeconds = start.ToEpochSeconds();
        List<AllianceMissions.Candidate> candidates = Missions()
            .Where(metadata => metadata.Basic.Repeat == repeat)
            .Select(metadata => {
                bool held = TryGetQuest(metadata.Id, out Quest? quest) && quest.StartTime >= startSeconds;
                return new AllianceMissions.Candidate(metadata.Id, metadata.Basic.Alliance, metadata.Basic.Rank, held,
                    !held && CanStart(metadata));
            })
            .ToList();
        HashSet<int> picks = repeat == 2 ? dailyMissions : weeklyMissions;
        picks.Clear();
        IReadOnlyList<FameTable.PickMethod> methods = session.TableMetadata.FameTable.PickMethods;
        for (int i = 0; i < methods.Count; i++) {
            if (methods[i].Repeat == repeat) {
                picks.UnionWith(AllianceMissions.Pick(methods[i], candidates, AllianceMissions.Seed(session.CharacterId, start, i)));
            }
        }
        if (repeat == 2) {
            dailyMissionsStart = start;
            session.Send(QuestPacket.DailyAllianceMissions(drop, picks));
        } else {
            weeklyMissionsStart = start;
            session.Send(QuestPacket.WeeklyAllianceMissions(drop, picks));
        }
    }

    /// <summary>
    /// Accept all (Quest 34): starts each of the alliance's missions in the lists sent that can be started.
    /// </summary>
    /// <returns>The number of quests started.</returns>
    public int StartAllianceMissions(AllianceType alliance) {
        IEnumerable<QuestMetadata> listed = dailyMissions.Concat(weeklyMissions)
            .Select(questId => session.QuestMetadata.TryGet(questId, out QuestMetadata? metadata) ? metadata : null)
            .OfType<QuestMetadata>();
        int started = 0;
        foreach (int questId in AllianceMissions.AcceptAll(listed, alliance).ToList()) {
            if (Start(questId) == QuestError.none) {
                started++;
            }
        }
        return started;
    }

    /// <summary>
    /// Complete all (Quest 35): completes each held alliance quest of the alliance of repeat 2 or 3 whose conditions are
    /// done (CanCompleteAllQuests).
    /// </summary>
    /// <returns>The number of quests completed.</returns>
    public int CompleteAllianceQuests(AllianceType alliance) {
        int completed = 0;
        foreach (Quest quest in characterValues.Values.Concat(accountValues.Values).OrderBy(quest => quest.Id).ToList()) {
            if (AllianceMissions.CompleteAll(quest.Metadata.Basic, quest.State, alliance) && CanComplete(quest) && Complete(quest)) {
                completed++;
            }
        }
        return completed;
    }

    // Quest sub-type 33 (UIAllianceQuestDialog::FUN_140bf8c30, unit_140bf60f0_uialliancequestdialog.cpp:654): a quest in
    // progress whose basic property allows it is completed without its conditions for completion tickets (item tag
    // FameCompletionTicket), as many as calcFameCompletionTicketCount gives for its rank. The tickets are taken only
    // when the quest was completed (a full bag refuses it unless quest items go by mail). The client offers the
    // tickets only with FameCompletionTicket on (CanUseCompletionTicket, :599).
    public const string CompletionTicketFeature = "FameCompletionTicket";

    public bool CompleteWithTickets(int questId) {
        if (!session.ServerTableMetadata.FeatureTable.IsOn(CompletionTicketFeature)) {
            return false;
        }
        if (!TryGetQuest(questId, out Quest? quest) || quest.State != QuestState.Started || !quest.Metadata.Basic.CompletionTicket) {
            return false;
        }

        QuestMetadataBasic basic = quest.Metadata.Basic;
        int cost = Lua.CalcFameCompletionTicketCount((int) basic.Alliance, basic.Rank);
        if (cost <= 0) {
            return false;
        }

        // The window lists only quests in progress (the client drops an expired one).
        if (IsExpired(quest)) {
            return false;
        }
        // Only spendable tickets count (not locked, unlocking or expired), as the take needs. The tickets are stored
        // as taken in the completion's own save (Complete's consume), not in a second one after it: a refused or
        // failed second save left the quest completed and rewarded with the tickets kept. And the bag lock is no
        // longer held around Complete, whose purchase save takes the account lock: a session save takes the account
        // lock and then the bag lock, so the two could wait on each other.
        IReadOnlyList<(long Uid, int Amount)>? plan = session.Item.Inventory.PlanConsume([new IngredientInfo(ItemTag.FameCompletionTicket, cost)]);
        if (plan == null) {
            return false;
        }
        List<(long Uid, int Amount)> parts = plan.GroupBy(part => part.Uid).Select(group => (group.Key, group.Sum(part => part.Amount))).ToList();
        return Complete(quest, bypassConditions: true, consume: parts);
    }

    private List<QuestMetadata> Missions() {
        if (missionMetadata == null) {
            missionMetadata = session.QuestMetadata.GetQuestsByType(QuestType.AllianceQuest).Where(AllianceMissions.IsMission).ToList();
            missionWeekday = missionMetadata.Where(metadata => metadata.Basic.Repeat == 3)
                .Select(metadata => metadata.Basic.ResetWeekday)
                .FirstOrDefault(weekday => weekday != 0);
        }
        return missionMetadata;
    }

    // The reset weekday of the weekly missions (all of them have the same, usePeriod "fri"); 0 none, taken as sunday
    // (AllianceMissions.PeriodStart).
    private int MissionWeekday() {
        Missions();
        return missionWeekday;
    }

    // The held missions of the repeat the reset drops that were started before the period and are not completed.
    private void DropMissions(int repeat, DateTime start) {
        foreach (Quest quest in characterValues.Values.Concat(accountValues.Values).ToList()) {
            if (quest.Metadata.Basic.Repeat == repeat && AllianceMissions.Dropped(quest.Metadata, quest.State, quest.StartTime, start)) {
                Remove(quest);
            }
        }
    }

    // At login, before the quests are sent: the held missions whose period ended are dropped, as the daily reset
    // would have done.
    private void DropEndedMissions(DateTime now) {
        DropMissions(2, AllianceMissions.PeriodStart(2, 0, now));
        DropMissions(3, AllianceMissions.PeriodStart(3, MissionWeekday(), now));
    }

    /// <summary>
    /// The daily quest resets (QuestDailyReset): the held daily missions, daily field quests and wedding missions are
    /// dropped as the client drops them on Quest 0x19, 0x1E and 0x26, then those are sent. now is the start of the day
    /// the reset begins (AllianceMissions.ResetPeriodStart). A reset that fires before that midnight (timer drift, a
    /// clock change) waits for it on the session's queue: dropped at once, a daily completed earlier that day could be
    /// taken and rewarded again before midnight. A player who logs out before then gets the login check instead.
    /// </summary>
    public void ResetDailyQuests(DateTime now) {
        DateTime day = AllianceMissions.ResetPeriodStart(2, 0, now);
        if (now < day) {
            // At midnight, on the player's field (see ResetMissionAttacks).
            session.Scheduler.Schedule(() => session.RunAsPlayer(() => ResetDailyQuests(day)), day - now);
            return;
        }
        List<Quest> dropped = DropDailyQuests(day, true);
        session.Send(QuestPacket.DailyMissionReset(new DateTimeOffset(day).ToUnixTimeSeconds()));
        session.Send(QuestPacket.FieldQuestReset());
        session.Send(QuestPacket.WeddingMissionReset());
        // The grants start quests, which store on their own (the quest's row, its accept items, a completion the start
        // fills): the reset is taken inside a store (BeginWithResets), so they run once that store has given the account
        // lock back (GameSession.AfterStore), as the dungeon reset's mail does; at once when the reset waited for
        // midnight. Their start packets come after the reset's other packets then.
        session.AfterStore(() => {
            RestartGrantedToday(dropped, day);
            GrantDailyQuests(day);
        });
    }

    // A login or channel change between midnight and the reset already granted the day (stamp = day): the reset's
    // drop took those rows and the grant is not due again. The ones granted that day and not completed are started
    // again; a completed one stays dropped (its reward was paid), as a second grant would pay it twice. The daily
    // missions start again only while the DailyMission feature is on (a re-ingest may have turned it off since).
    private void RestartGrantedToday(List<Quest> dropped, DateTime day) {
        Character character = session.Player.Value.Character;
        long dayStart = day.ToEpochSeconds();
        bool dailyMission = session.ServerTableMetadata.FeatureTable.IsOn("DailyMission");
        List<int> restarted = [];
        foreach (Quest quest in dropped) {
            long stamp = QuestDailyReset.KindOf(quest.Metadata.Basic) switch {
                QuestDailyReset.Kind.FieldQuest => character.FieldQuestGrantTime,
                QuestDailyReset.Kind.WeddingMission => character.WeddingMissionGrantTime,
                QuestDailyReset.Kind.DailyMission when dailyMission && DailyQuestGrant.IsDailyMission(quest.Metadata) => character.DailyMissionGrantTime,
                _ => 0,
            };
            if (stamp != dayStart || quest.StartTime < dayStart || quest.State == QuestState.Completed) {
                continue;
            }
            if (Start(quest.Id) == QuestError.none) {
                restarted.Add(quest.Id);
            }
        }
        if (restarted.Count > 0) {
            logger.Information("Daily quest reset of {CharacterId}: started again {QuestIds}, granted earlier the same day", session.CharacterId, restarted);
        }
    }

    // The quests the server grants (DailyQuestGrant), at login after the login drop and at the daily reset after its
    // packets. now: the local time of the period to grant.
    // The mission point ladder and the daily missions (questType 3, guide 3-5) show only in the daily mission window,
    // which the client keeps shut while the DailyMission feature is off (UIDailyMissionDialog::FUN_140bffff0); then
    // they are not granted. The level guide quests (guide 1-2, the levelup window) do not depend on it.
    private void GrantDailyQuests(DateTime now) {
        GrantFieldQuest(now);
        if (session.ServerTableMetadata.FeatureTable.IsOn("DailyMission")) {
            GrantMissionPoints(now);
            GrantDailyMissions(now);
        }
        GrantWeddingMissions(now);
    }

    // The day's wedding missions of a married player: WeddingMissionsPerDay of the wedding missions whose guide band
    // holds the level and the player can start, in the character's order of the day. Only while the marriage counts
    // wedding exp (married, or a divorce filed and not yet done; MarriageExpRules); once a day, and not while a
    // wedding mission is held. A player who marries during the day gets them at the next login or reset.
    private void GrantWeddingMissions(DateTime now) {
        Character character = session.Player.Value.Character;
        DateTime day = now.Date;
        Marriage marriage = session.Marriage.Marriage;
        if (marriage.Id == 0 || !MarriageExpRules.CountsWeddingExp(marriage.Status)
            || !DailyQuestGrant.Due(character.WeddingMissionGrantTime, day) || HoldsAny(DailyQuestGrant.IsWeddingMission)) {
            return;
        }
        IEnumerable<QuestMetadata> candidates = GrantPool().Where(metadata => DailyQuestGrant.IsWeddingMission(metadata)
            && DailyQuestGrant.InBand(metadata.Basic, character.Level));
        List<int> granted = [];
        foreach (QuestMetadata metadata in DailyQuestGrant.DailyMissionOrder(candidates, session.CharacterId, day, DailyQuestGrant.WeddingMissionSeedIndex)) {
            if (granted.Count >= DailyQuestGrant.WeddingMissionsPerDay) {
                break;
            }
            if (Start(metadata.Id) == QuestError.none) {
                granted.Add(metadata.Id);
            }
        }
        if (granted.Count == 0) {
            return;
        }
        character.WeddingMissionGrantTime = day.ToEpochSeconds();
        logger.Information("Wedding missions of {CharacterId}: granted {QuestIds}", session.CharacterId, granted);
    }

    // The day's daily missions: in each guideGroup, DailyMissionsPerGroup of the group's daily missions whose guide
    // band holds the level and the player can start, in the character's order of the day (DailyQuestGrant). Once a
    // day; a group that holds a daily mission (from before the grant was kept) is left as it is.
    private void GrantDailyMissions(DateTime now) {
        Character character = session.Player.Value.Character;
        DateTime day = now.Date;
        if (!DailyQuestGrant.Due(character.DailyMissionGrantTime, day)) {
            return;
        }
        List<int> granted = [];
        for (int group = 0; group < DailyQuestGrant.DailyMissionGroups; group++) {
            int g = group;
            if (HoldsAny(metadata => DailyQuestGrant.IsDailyMission(metadata) && metadata.Basic.GuideGroup == g)) {
                continue;
            }
            IEnumerable<QuestMetadata> candidates = GrantPool().Where(metadata => DailyQuestGrant.IsDailyMission(metadata)
                && metadata.Basic.GuideGroup == g && DailyQuestGrant.InBand(metadata.Basic, character.Level));
            int count = 0;
            foreach (QuestMetadata metadata in DailyQuestGrant.DailyMissionOrder(candidates, session.CharacterId, day, g)) {
                if (count >= DailyQuestGrant.DailyMissionsPerGroup) {
                    break;
                }
                if (!TryGetQuest(metadata.Id, out _) && Start(metadata.Id) == QuestError.none) {
                    granted.Add(metadata.Id);
                    count++;
                }
            }
        }
        if (granted.Count == 0) {
            return;
        }
        character.DailyMissionGrantTime = day.ToEpochSeconds();
        logger.Information("Daily missions of {CharacterId}: granted {QuestIds}", session.CharacterId, granted);
    }

    // The week's mission point ladder: every mission point mission whose guide band holds the level (KR: 70900001-003
    // for 1-49, 70900011-013 for 50-99), each one the player can start. Once a week from the Friday start, and not
    // while a mission point mission is held: a player who reaches level 50 mid-week keeps the old band's ladder until
    // the next Friday.
    private void GrantMissionPoints(DateTime now) {
        Character character = session.Player.Value.Character;
        DateTime week = DailyQuestGrant.MissionPointWeekStart(now);
        if (!DailyQuestGrant.Due(character.MissionPointGrantTime, week) || HoldsAny(DailyQuestGrant.IsMissionPoint)) {
            return;
        }
        List<int> granted = [];
        foreach (QuestMetadata metadata in GrantPool().Where(DailyQuestGrant.IsMissionPoint)) {
            if (DailyQuestGrant.InBand(metadata.Basic, character.Level) && Start(metadata.Id) == QuestError.none) {
                granted.Add(metadata.Id);
            }
        }
        if (granted.Count == 0) {
            return;
        }
        character.MissionPointGrantTime = week.ToEpochSeconds();
        logger.Information("Mission point missions of {CharacterId}: granted {QuestIds}", session.CharacterId, granted);
    }

    // The quests a grant may start (DailyQuestGrant), in id order, read once.
    private List<QuestMetadata> GrantPool() {
        return grantPool ??= session.QuestMetadata.GetQuests()
            .Where(metadata => (DailyQuestGrant.IsMissionPoint(metadata) || DailyQuestGrant.IsDailyMission(metadata) || DailyQuestGrant.IsWeddingMission(metadata))
                               && PlayedClientQuests.Known(metadata.Basic))
            .OrderBy(metadata => metadata.Id)
            .ToList();
    }
    private List<QuestMetadata>? grantPool;

    // The day's field quest: the day's pick of the field quest group, when the player can start it (level 50, the
    // required quest 91000015 completed, the played client has it). Once a day, and not while a field quest of the day
    // is held. At login, at the daily reset and when a quest is completed (the required one).
    private void GrantFieldQuest(DateTime now) {
        Character character = session.Player.Value.Character;
        DateTime day = now.Date;
        if (!DailyQuestGrant.Due(character.FieldQuestGrantTime, day) || HoldsAny(DailyQuestGrant.IsFieldQuest)) {
            return;
        }
        foreach (int questId in GroupPicks(DailyQuestGrant.FieldQuestGroup, now)) {
            if (TryGetQuest(questId, out Quest? held) && !CanStartAgain(held)
                || !session.QuestMetadata.TryGet(questId, out QuestMetadata? metadata) || !DailyQuestGrant.IsFieldQuest(metadata)
                || Start(questId) != QuestError.none) {
                continue;
            }
            character.FieldQuestGrantTime = day.ToEpochSeconds();
            logger.Information("Daily field quest of {CharacterId}: granted {QuestId}", session.CharacterId, questId);
        }
    }

    // Whether a held quest (any state) matches.
    private bool HoldsAny(Func<QuestMetadata, bool> match) {
        return characterValues.Values.Concat(accountValues.Values).Any(quest => match(quest.Metadata));
    }

    // atReset: the reset (every row of the three kinds, mission points by their Friday); else the login check, before
    // the quests are sent (the rows a missed reset would have dropped).
    // Returns the rows dropped.
    private List<Quest> DropDailyQuests(DateTime now, bool atReset) {
        int missions = 0, fieldQuests = 0, weddingMissions = 0;
        List<Quest> dropped = [];
        foreach (Quest quest in characterValues.Values.Concat(accountValues.Values).ToList()) {
            if (!QuestDailyReset.Dropped(quest.Metadata.Basic, quest.StartTime, now, atReset) || !Remove(quest)) {
                continue;
            }
            dropped.Add(quest);
            switch (QuestDailyReset.KindOf(quest.Metadata.Basic)) {
                case QuestDailyReset.Kind.DailyMission:
                    missions++;
                    break;
                case QuestDailyReset.Kind.FieldQuest:
                    fieldQuests++;
                    break;
                case QuestDailyReset.Kind.WeddingMission:
                    weddingMissions++;
                    break;
            }
        }
        if (!atReset && missions + fieldQuests + weddingMissions == 0) {
            return dropped;
        }
        logger.Information("Daily quest {Reset} of {CharacterId}: dropped {Missions} daily missions, {FieldQuests} field quests, {WeddingMissions} wedding missions",
            atReset ? "reset" : "login check", session.CharacterId, missions, fieldQuests, weddingMissions);
        return dropped;
    }

    /// <summary>
    /// Gets available quests that the npc can give or can be completed.
    /// </summary>
    public SortedDictionary<int, QuestMetadata> GetAvailableQuests(int npcId) {
        var results = new SortedDictionary<int, QuestMetadata>();
        IEnumerable<QuestMetadata> allQuests = session.QuestMetadata.GetQuestsByNpc(npcId);

        // Get any new quests that can be started
        foreach (QuestMetadata metadata in allQuests) {
            if (TryGetQuest(metadata.Id, out Quest? quest) && quest.State == QuestState.Completed && !CanStartAgain(quest)
                && !HeldFromAnotherTerm(quest)) {
                continue;
            }

            if (!session.Quest.CanStart(metadata)) {
                continue;
            }

            if (!results.TryAdd(metadata.Id, metadata)) {
                // error
            }
        }

        // Get any quests that are in progress and npc is the completion npc
        foreach ((int id, Quest quest) in session.Quest.characterValues) {
            if (quest.Metadata.Basic.CompleteNpc == npcId && quest.State != QuestState.Completed && PlayedClientQuests.Known(quest.Metadata.Basic)) {
                if (!results.TryAdd(id, quest.Metadata)) {
                    // error
                }
            }
        }

        foreach ((int id, Quest quest) in session.Quest.accountValues) {
            if (quest.Metadata.Basic.CompleteNpc == npcId && quest.State != QuestState.Completed && PlayedClientQuests.Known(quest.Metadata.Basic)) {
                if (!results.TryAdd(id, quest.Metadata)) {
                    // error
                }
            }
        }

        return results;
    }

    // Quest 7: seconds an expiry may come early (the client's clock ahead of the server's).
    public const long ExpirySlack = 60;

    /// <summary>
    /// Quest 7: drops the named quests that can expire (QuestRules.CanExpire) and whose end time has come (IsExpired),
    /// and tells the client which. The client sends a quest only once its own end time has come (CQuestManager::
    /// FUN_1416d3010, questmanager_2.cpp:2157), so one that is not over yet stays: it used to be dropped on the word
    /// of the client, a quest that cannot be abandoned (disableGiveup) too. The client sends each quest once (it keeps
    /// the value it sent and sends again only on a change), so with its clock a little ahead of the server's a refused
    /// quest would stay started until the next login: ExpirySlack seconds are allowed for that.
    /// </summary>
    public void Expired(IList<int> questIds) {
        var expired = new List<int>();
        foreach (int questId in questIds) {
            if (TryGetQuest(questId, out Quest? quest) && QuestRules.CanExpire(quest.Metadata.Basic, quest.State) && IsExpired(quest, ExpirySlack)
                && Drop(quest)) {
                expired.Add(questId);
            }
        }
        if (expired.Count > 0) {
            session.Send(QuestPacket.Expired(expired));
        }
    }

    /// <summary>
    /// Takes a quest in progress off the player's list, for an abandon (Quest 2) or an expiry (Quest 7): the client
    /// drops it the same way on either answer (modes 6 and 7, questmanager_2.cpp:1058-1075). A quest that was
    /// completed before and started again goes back to what it was before that start: completed, with its count and
    /// the start and end time of its last completion (Start kept them). The client offers it again, and with the old
    /// start time the server takes that accept as it took the one just dropped. Any other quest's row is deleted.
    /// Before, an expired repeat quest lost its row and with it its completion count.
    /// </summary>
    public bool Drop(Quest quest) {
        if (quest.CompletionCount > 0) {
            quest.State = QuestState.Completed;
            quest.StartTime = quest.LastStartTime;
            quest.EndTime = quest.LastEndTime;
            quest.LastStartTime = 0;
            quest.LastEndTime = 0;
            return true;
        }
        return Remove(quest, keepAcceptReward: true);
    }

    // The quests whose rows a save found gone (GameStorage's GoneQuests: a new run of their event deleted them) leave the
    // session, and the client drops each with Quest 5, as at the epic restart below. One accepted again since has a row.
    public void DropGone(IReadOnlyCollection<(long OwnerId, int QuestId)> gone) {
        if (gone.Count == 0) {
            return;
        }
        using GameStorage.Request db = session.GameStorage.Context();
        foreach (IGrouping<long, int> quests in gone.GroupBy(quest => quest.OwnerId, quest => quest.QuestId)) {
            HashSet<int> stored = db.StoredQuests(quests.Key, quests.ToArray());
            IDictionary<int, Quest> held = quests.Key == session.AccountId ? accountValues : characterValues;
            foreach (int questId in quests.Except(stored).Where(held.Remove)) {
                session.Send(QuestPacket.Reset(questId));
            }
        }
    }

    // The epic quest restart (EpicRestart): every epic quest of the character the event does not keep is deleted,
    // done or not, and the client drops each with Quest 5 (questId, 0), its forced removal (questmanager_2.cpp:1053:
    // RemoveQuest(id, 1); the abandon and expiry modes keep a rewarded quest). The rows of all of them go in one store
    // with what alsoSave writes for the removed ids; undo puts back what alsoSave changed in memory. The removed ids, or
    // null when the store was refused: then every quest is held as before and nothing was sent.
    public List<int>? ResetEpicQuests(Func<int, bool> kept, Func<GameStorage.Request, IReadOnlySet<int>, bool>? alsoSave = null, Action? undo = null) {
        List<int> removed = characterValues.Values
            .Where(quest => quest.Metadata.Basic is { Type: QuestType.EpicQuest, Account: <= 0 } && !kept(quest.Id))
            .Select(quest => quest.Id)
            .ToList();
        HashSet<int> removedIds = removed.ToHashSet();
        // The epic quests abandoned before the restart too: only their accept grants are left.
        bool Restarted(int id) => removedIds.Contains(id) || (!kept(id) && !characterValues.ContainsKey(id)
            && session.QuestMetadata.TryGet(id, out QuestMetadata? metadata) && metadata.Basic.Type == QuestType.EpicQuest);

        bool stored = session.TrySavePurchase(db => {
            if (!db.DeleteQuests(session.CharacterId, removed) || !db.DeleteQuestAcceptRewards(session.CharacterId, Restarted)) {
                return false;
            }
            if (alsoSave != null && !alsoSave(db, removedIds)) {
                return false;
            }
            // Under the account lock, so no session save after the commit writes the rows again.
            db.AfterCommit(() => {
                foreach (int questId in removed) {
                    characterValues.Remove(questId);
                }
            });
            return true;
        }, () => undo?.Invoke());
        if (!stored) {
            return null;
        }
        foreach (int questId in removed) {
            session.Send(QuestPacket.Reset(questId));
        }
        return removed;
    }

    // The chapter book entries whose points were paid: begin and end quest both completed (CompleteChapter).
    public List<ChapterBookTable.Entry> PaidChapters() {
        return session.TableMetadata.ChapterBookTable.Entries.Values
            .Where(entry => TryGetQuest(entry.BeginQuestId, out Quest? begin) && begin.State == QuestState.Completed
                            && TryGetQuest(entry.EndQuestId, out Quest? end) && end.State == QuestState.Completed)
            .ToList();
    }

    // Deletes the quest's row and, unless kept (Drop), the grant of its accept items: a reset quest starts from nothing.
    public bool Remove(Quest quest, bool keepAcceptReward = false) {
        using GameStorage.Request db = session.GameStorage.Context();
        if (quest.Metadata.Basic.Account > 0) {
            return accountValues.Remove(quest.Id) && db.DeleteQuest(session.AccountId, quest.Id, keepAcceptReward);
        }
        return characterValues.Remove(quest.Id) && db.DeleteQuest(session.CharacterId, quest.Id, keepAcceptReward);
    }

    // A quest-only drop (constraintsQuest: a global drop set, or an individual drop row) is for a player with a started
    // quest that still needs the item on this map: an item_exist condition naming the item (and the map, when it names
    // maps) below its count. KR has 39 such global drop sets, all for item_exist quests (10001270 needs 15 of 30000043
    // from the monsters of map 2000136), and 432 individual drop rows.
    public bool NeedsItem(int itemId, int mapId) {
        return QuestRules.UpdateCandidates(characterValues.Values.Concat(accountValues.Values), ConditionType.item_exist)
            .Where(quest => quest.State == QuestState.Started)
            .SelectMany(quest => quest.Conditions.Values)
            .Any(condition => condition.Metadata is { Type: ConditionType.item_exist, Codes: not null }
                              && condition.Counter < condition.Metadata.Value
                              && condition.Metadata.Check(session, targetLong: mapId, codeLong: itemId));
    }

    // The held count of an item changed (InventoryManager: added, removed or consumed): each started quest's
    // item_exist condition for the item takes the count the player holds now, up or down (QuestRules.HeldItem), and
    // gets an update when it moved. A drop or sale below the count takes a met condition back, as the client does.
    public void UpdateHeld(int itemId) {
        UpdateHeld(metadata => QuestRules.HeldItem(metadata) is var item && item != 0 && (itemId == 0 || item == itemId));
    }

    // The player's meso changed (CurrencyManager): meso_donation conditions take the meso the player has now, up or
    // down (QuestRules.HeldMeso).
    public void UpdateMeso() {
        UpdateHeld(QuestRules.HeldMeso);
    }

    // The worn items changed (EquipManager: equip or unequip): equip_exist conditions take the count of their items
    // worn now, up or down (QuestRules.EquippedCount).
    public void UpdateEquipped() {
        UpdateHeld(QuestRules.HeldEquip);
    }

    private void UpdateHeld(Func<ConditionMetadata, bool> match) {
        foreach (Quest quest in HeldCandidates(match)) {
            if (!CountHeld(quest, match)) {
                continue;
            }
            session.Send(QuestPacket.Update(quest));
            if ((quest.Metadata.Basic.Type == QuestType.FieldMission || StampQuests().Contains(quest.Id)) && CanComplete(quest)) {
                CompleteAutomatic(quest);
            }
        }
    }

    // Any held-count condition (QuestRules.IsHeldCount): the item, meso and worn-item counts the client keeps itself.
    private static bool AnyHeld(ConditionMetadata metadata) => QuestRules.IsHeldCount(metadata);

    // The started quests with a held-count condition the match takes.
    private List<Quest> HeldCandidates(Func<ConditionMetadata, bool> match) {
        return characterValues.Values.Concat(accountValues.Values)
            .Where(quest => quest.State == QuestState.Started && PlayedClientQuests.Known(quest.Metadata.Basic)
                            && quest.Conditions.Values.Any(condition => match(condition.Metadata)))
            .ToList();
    }

    // Sets the quest's held-count conditions the match takes to the count held now. True when one moved.
    private bool CountHeld(Quest quest, Func<ConditionMetadata, bool> match) {
        bool changed = false;
        foreach (Quest.Condition condition in quest.Conditions.Values) {
            if (!QuestRules.IsHeldCount(condition.Metadata) || !match(condition.Metadata)) {
                continue;
            }
            int counter = QuestRules.HeldCounter(condition.Metadata, HeldCount(condition.Metadata));
            if (counter != condition.Counter) {
                condition.Counter = counter;
                changed = true;
            }
        }
        return changed;
    }

    // What the client counts for a held-count condition (CQuestManager::UpdateQuestProgress): the held amount of the
    // item, the meso, or the worn listed items.
    private long HeldCount(ConditionMetadata metadata) {
        if (QuestRules.HeldMeso(metadata)) {
            return session.Currency.Meso;
        }
        if (QuestRules.HeldEquip(metadata)) {
            var equips = session.Item.Equips;
            return QuestRules.EquippedCount(metadata, equips.Gear.Values.Concat(equips.Outfit.Values).Concat(equips.Outfit2.Values)
                .Select(item => item.Id));
        }
        int item = QuestRules.HeldItem(metadata);
        return session.Item.Inventory.Find(item).Sum(held => (long) held.Amount);
    }

    // Whether the player's client shows that npc in that field by its quest mask (table/questmasknpc.xml): true for an
    // npc with no mask there.
    public bool MaskShows(int mapId, int npcId) {
        if (!session.TableMetadata.QuestMaskNpcTable.Fields.TryGetValue(mapId, out IReadOnlyDictionary<int, QuestMaskNpcTable.Mask>? masks)
            || !masks.TryGetValue(npcId, out QuestMaskNpcTable.Mask? mask)) {
            return true;
        }
        return QuestMaskRules.Visible(mask, MaskState);
    }

    // A quest as a quest mask reads it (QuestMaskRules.Visible): its state and whether its conditions are met, null
    // when the player has none.
    public (QuestState? State, bool ConditionsMet) MaskState(int questId) {
        return TryGetQuest(questId, out Quest? quest) && quest.State != QuestState.None
            ? (quest.State, CanComplete(quest))
            : (null, false);
    }

    public bool TryGetQuest(int questId, [NotNullWhen(true)] out Quest? quest) {
        return characterValues.TryGetValue(questId, out quest) || accountValues.TryGetValue(questId, out quest);
    }

    // The job the character takes when it completes this quest: its job's end quest in changeJob.xml (the awakening).
    private Job? JobAdvancedBy(int questId) {
        return session.TableMetadata.ChangeJobTable.Entries.TryGetValue(session.Player.Value.Character.Job, out ChangeJobMetadata? metadata)
               && metadata.EndQuestId == questId
            ? metadata.ChangeJob
            : null;
    }

    // The condition types that count completed quests, with the quest's id or its chapter as the code. quest_accept is
    // one: a quest completed was accepted.
    private static readonly ConditionType[] CompletionTypes = [
        ConditionType.quest, ConditionType.quest_clear, ConditionType.quest_revise_achieve, ConditionType.quest_accept,
        ConditionType.field_mission, ConditionType.quest_clear_by_chapter,
    ];
    private bool caughtUp;
    // The completed quests the catch-up does not count (QuestRules.NotFromPlay), as they were at its start.
    private HashSet<int> notFromPlay = [];

    // Once per session, in the first field that counts progress: what completed quests brought and a crash (or a failed
    // save) lost with the character's memory is made up from the stored quests. All of it is a comparison with what
    // should be there at least, so a second run changes nothing; the entry's save stores it.
    //  - the levels of exp stored with a quest;
    //  - the awakening of a character whose end quest is completed;
    //  - the trophies and the started quests that count quests done once.
    // A step that fails is logged and left out: it must not keep the player out of the field.
    public void CatchUpProgress() {
        if (caughtUp || session.Field == null || session.Field.NoRewards) {
            return;
        }
        caughtUp = true;
        CatchUpStep("levels", session.Exp.TakeStoredLevels);
        notFromPlay = QuestRules.NotFromPlay(characterValues.Values.Concat(accountValues.Values));
        CatchUpStep("awakening", CatchUpAwakening);
        foreach (ConditionType type in CompletionTypes) {
            CatchUpStep(type.ToString(), () => session.Achievement.CatchUp(type, (condition, accountWide) => CompletedOnce(condition, accountWide)));
        }
        CatchUpStep("quests", CatchUpQuests);
    }

    private void CatchUpStep(string name, Action step) {
        try {
            step();
        } catch (Exception ex) {
            logger.Error(ex, "Login catch-up of {CharacterId}: {Step} not made up", session.CharacterId, name);
        }
    }

    private void CatchUpQuests() {
        foreach (Quest quest in characterValues.Values.Concat(accountValues.Values).ToList()) {
            // A field mission counts only in its field and a mentoring mission from its day on.
            if (quest.State != QuestState.Started || quest.Metadata.Basic.Type is QuestType.FieldMission or QuestType.MentoringMission) {
                continue;
            }
            bool changed = false;
            foreach (Quest.Condition condition in quest.Conditions.Values) {
                if (condition.Counter >= condition.Metadata.Value || !CompletionTypes.Contains(condition.Metadata.Type)) {
                    continue;
                }
                // Only quests completed after this one was started. The times are whole seconds: one completed in the
                // second of the start may have come before it and is left out.
                int counted = (int) Math.Min(condition.Metadata.Value, CompletedOnce(condition.Metadata, quest.Metadata.Basic.Account > 0, quest.StartTime));
                if (counted > condition.Counter) {
                    condition.Counter = counted;
                    changed = true;
                }
            }
            if (changed) {
                session.Send(QuestPacket.Update(quest));
            }
        }
    }

    // The end quest's completion and the job were stored apart before, so a crash between them left a character that had
    // done the quest and could never awaken. The awakening's trophy (subjob_change) tells it from one that was set back
    // to its first job on purpose: it is counted with every awakening and stored by the same save as the job, so once
    // it is counted the job is left as it is. An end quest completed by a level potion or a GM command says nothing
    // about the job either. An awakened character whose trophy was lost only gets the count.
    private void CatchUpAwakening() {
        Job job = session.Player.Value.Character.Job;
        foreach ((Job from, ChangeJobMetadata change) in session.TableMetadata.ChangeJobTable.Entries) {
            if (job != from && job != change.ChangeJob) {
                continue;
            }
            if (!TryGetQuest(change.EndQuestId, out Quest? quest) || quest.State != QuestState.Completed || notFromPlay.Contains(quest.Id)
                || !session.Achievement.NeverCounted(ConditionType.subjob_change, (long) change.ChangeJob)) {
                return;
            }
            if (job == from) {
                logger.Information("Character {CharacterId} completed quest {QuestId} without its job change: {Job} now", session.CharacterId, quest.Id, change.ChangeJob);
                AdvanceJob(change.ChangeJob);
            } else {
                CountAwakening(change.ChangeJob);
            }
            return;
        }
    }

    // The quests done once that a condition counts, completed after a time: its counter is at least this. Repeatable
    // quests are left out (only the last completion is known), and so are quests completed by a level potion or a GM
    // command, which counted nothing. An account quest may have been completed by another character of the account, so it
    // is counted only for the account's own trophies and quests.
    private int CompletedOnce(ConditionMetadata condition, bool accountWide, long after = 0) {
        if (condition.Target != null || condition.PartyCount > 0 || condition.GuildPartyCount > 0) {
            return 0;
        }
        bool byChapter = condition.Type == ConditionType.quest_clear_by_chapter;
        // Most conditions name one quest: it is looked up instead of reading every quest.
        IEnumerable<Quest> quests = !byChapter && condition.Codes is { Integers: not null, Range: null, Ranges: null }
            ? condition.Codes.Integers.Distinct().Select(id => TryGetQuest(id, out Quest? quest) ? quest : null).OfType<Quest>()
            : characterValues.Values.Concat(accountValues.Values);
        return quests.Count(quest => quest.State == QuestState.Completed
            // A quest counts as accepted from its start on, not from its end.
            && (condition.Type == ConditionType.quest_accept ? quest.StartTime : quest.EndTime) > after
            && quest.Metadata.Basic.Repeat == 0
            && (accountWide || quest.Metadata.Basic.Account == 0)
            && (condition.Type != ConditionType.field_mission || quest.Metadata.Basic.Type == QuestType.FieldMission)
            && !notFromPlay.Contains(quest.Id)
            && condition.Check(session, codeLong: byChapter ? quest.Metadata.Basic.ChapterId : quest.Id));
    }

    private void TryJobAdvance(int questId) {
        if (JobAdvancedBy(questId) is { } job) {
            AdvanceJob(job);
        }
    }

    private void AdvanceJob(Job job) {
        session.Config.Skill.AdvanceJob(job);
        CountAwakening(job);
        session.Player.RaiseFlag(PlayerObjectFlag.Job);
    }

    private void CountAwakening(Job job) {
        // As the job script's confirm does: the job trophies count the new job and the other players' copy of the
        // character follows it. The row was the old job's.
        session.ConditionUpdate(ConditionType.job, codeLong: (int) job.Code());
        // subjob_change (90100000-11, "Change jobs to Saint Knight"): the code is the advanced job, changeJob.xml's
        // changeSubJobCode (101 for Knight II).
        session.ConditionUpdate(ConditionType.subjob_change, codeLong: (int) job);
    }

    public void AddFamePoints(AllianceType alliance, int amount) {
        AddFame(alliance, amount);
        NotifyFame(alliance, amount);
    }

    // The points in memory only. A fame gain comes with a quest's completion, made on the packet thread or on the thread
    // of a condition update (the field's): each gain reads and writes the points under the points' own lock (a leaf:
    // only the points and their packet), so one cannot undo another.
    private void AddFame(AllianceType alliance, int amount) {
        if (amount == 0) {
            return;
        }
        IDictionary<AllianceType, int> famePoints = session.Player.Value.Unlock.FamePoints;
        lock (famePoints) {
            famePoints[alliance] = AllianceMissions.AddFame(famePoints.GetValueOrDefault(alliance), amount);
        }
    }

    // The alliance's fame points, sent to the client (the alliance mission window's reputation), and what a gain counts.
    private void NotifyFame(AllianceType alliance, int amount) {
        IDictionary<AllianceType, int> famePoints = session.Player.Value.Unlock.FamePoints;
        int points;
        lock (famePoints) {
            points = famePoints.GetValueOrDefault(alliance);
            session.Send(UserEnvPacket.FamePoint(alliance, points));
        }
        // The fame grade trophies (22500001 and on): code the alliance, target the grade. Every grade reached is
        // reported, so a gain that passes two grades counts both, and a character that held the fame before
        // fame_grade was counted gets its trophies at the next gain; a grade already counted moves nothing
        // (AchievementManager.Advances).
        foreach (int grade in FameLogRules.ReachedGrades(session.TableMetadata.FameTable, alliance, points)) {
            session.ConditionUpdate(ConditionType.fame_grade, targetLong: grade, codeLong: (int) alliance);
        }
        if (amount > 0 && FameLogRules.Roll(Random.Shared)) {
            AddFameLog(alliance, points, Random.Shared);
        }
    }

    // One fame log of the alliance's grade at these points that the character does not hold yet, sent to the client
    // (the fame board's history and its notice).
    public bool AddFameLog(AllianceType alliance, int points, Random random) {
        IDictionary<int, long> fameLogs = session.Player.Value.Unlock.FameLogs;
        FameTable table = session.TableMetadata.FameTable;
        int logId = FameLogRules.Pick(table, alliance, FameLogRules.Grade(table, alliance, points), fameLogs.Keys, random);
        if (logId == 0) {
            return false;
        }
        // The client keys its list by the time (uifamepointboarddialog.cpp), so no two logs share one.
        long time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (fameLogs.Count > 0) {
            time = Math.Max(time, fameLogs.Values.Max() + 1);
        }
        fameLogs[logId] = time;
        session.Send(UserEnvPacket.FameLog(logId, time));
        return true;
    }

    // The chapters quest questId ends: their first quest is completed too.
    // The quest itself counts as completed: it is asked while its completion is being stored.
    private List<ChapterBookTable.Entry> ChaptersEnded(int questId) {
        return session.TableMetadata.ChapterBookTable.Entries.Values
            .Where(entry => entry.EndQuestId == questId && TryGetQuest(entry.BeginQuestId, out Quest? quest)
                && (entry.BeginQuestId == questId || quest.State == QuestState.Completed))
            .ToList();
    }

    private List<Item> ChapterItems(List<ChapterBookTable.Entry> chapters) {
        var items = new List<Item>();
        foreach (ItemComponent component in chapters.SelectMany(entry => entry.Items)) {
            Item? item = session.Item.CreateItem(component.ItemId, component.Rarity, component.Amount);
            if (item == null) {
                logger.Error("Chapter reward {ItemId} could not be created", component.ItemId);
                continue;
            }
            items.Add(item);
        }
        return items;
    }

    // sign -1: takes the points of a store that failed back.
    private void AddChapterPoints(List<ChapterBookTable.Entry> chapters, int sign) {
        foreach (ChapterBookTable.Entry entry in chapters) {
            foreach (ChapterBookTable.Entry.SkillPoint point in entry.SkillPoints) {
                session.Config.AddSkillPoint(SkillPointSource.Chapter, sign * point.Amount, point.Rank, send: false);
            }
            if (entry.StatPoints > 0) {
                session.Config.AddStatPoint(AttributePointSource.Quest, sign * entry.StatPoints, send: false);
            }
        }
    }

    private void SendChapterPoints(List<ChapterBookTable.Entry> chapters) {
        if (chapters.Any(entry => entry.SkillPoints.Any())) {
            session.Config.LoadSkillPoints();
        }
        if (chapters.Any(entry => entry.StatPoints > 0)) {
            session.Config.AddStatPoint(AttributePointSource.Quest, 0);
        }
    }

    // The points only, for quests completed without their rewards (a level potion).
    private void CompleteChapter(int questId) {
        List<ChapterBookTable.Entry> chapters = ChaptersEnded(questId);
        AddChapterPoints(chapters, 1);
        SendChapterPoints(chapters);
    }

    public void CompleteFieldMission(int mission) {
        IReadOnlyDictionary<int, FieldMissionTable.Entry> rounds = session.TableMetadata.FieldMissionTable.Entries;
        if (mission != QuestRules.NextFieldMissionRound(rounds.Keys, session.Config.ExplorationProgress) ||
            !rounds.TryGetValue(mission, out FieldMissionTable.Entry? metadata)) {
            return;
        }

        int missionCompleteCount = characterValues.Values.Count(quest => quest.Metadata.Basic.Type == QuestType.FieldMission && quest.State == QuestState.Completed);
        missionCompleteCount += accountValues.Values.Count(quest => quest.Metadata.Basic.Type == QuestType.FieldMission && quest.State == QuestState.Completed);

        if (metadata.MissionCount > missionCompleteCount) {
            return;
        }

        // The round, its stat and skill points and its item's row are stored together, so a crash neither gives the
        // round twice nor loses its item. A failed save takes all back and gives nothing; the client may send the
        // round again.
        Item? item = metadata.Item == null ? null : session.Item.CreateItem(metadata.Item.ItemId, metadata.Item.Rarity, metadata.Item.Amount);
        if (metadata.Item != null && item == null) {
            logger.Error("Exploration round {Mission} item {ItemId} could not be created", mission, metadata.Item.ItemId);
        }
        int previous = session.Config.ExplorationProgress;
        bool applied = false;
        StoredGift? gift = StoredGift.Store(session, item == null ? [] : [item], alsoSave: db => {
            applied = true;
            session.Config.ExplorationProgress = metadata.MissionCount;
            if (metadata.StatPoints > 0) {
                session.Config.AddStatPoint(AttributePointSource.Exploration, metadata.StatPoints, send: false);
            }
            if (metadata.SkillPoints > 0) {
                session.Config.AddSkillPoint(SkillPointSource.Exploration, metadata.SkillPoints, metadata.SkillRank, send: false);
            }
            session.Config.Save(db);
            return true;
        }, undo: () => {
            if (applied) {
                session.Config.ExplorationProgress = previous;
                if (metadata.StatPoints > 0) {
                    session.Config.AddStatPoint(AttributePointSource.Exploration, -metadata.StatPoints, send: false);
                }
                if (metadata.SkillPoints > 0) {
                    session.Config.AddSkillPoint(SkillPointSource.Exploration, -metadata.SkillPoints, metadata.SkillRank, send: false);
                }
            }
        });
        if (gift == null) {
            logger.Warning("Exploration round {Mission} not stored, nothing given", mission);
            return;
        }
        session.Send(QuestPacket.UpdateExploration(session.Config.ExplorationProgress));

        gift.Hand();

        if (metadata.StatPoints > 0) {
            session.Config.AddStatPoint(AttributePointSource.Exploration, 0);
        }
        // The claim's answer (Quest 0x1a) shows only an item round. The client shows a skill or stat point round's
        // notice itself, when the field mission that reaches the round completes (CFieldMission::Complete @0x140d72df0,
        // unnamed/unit_140d72a60_questmissionclasses.cpp: s_reward_notify_skill_point, _sub_1 for awakening points);
        // the sources packet adds the points to those it counts.
        if (metadata.SkillPoints > 0) {
            session.Config.LoadSkillPoints();
        }
    }

    public void LevelPotion(int level, int lastQuest = 0) {
        List<IGrouping<int, QuestMetadata>> chapterQuestsGroups = session.QuestMetadata.GetQuestsByType(QuestType.EpicQuest)
            .Where(q => q.Require.Level <= level)
            .Where(q => q.Basic.Disabled == false)
            .GroupBy(q => q.Basic.ChapterId)
            .ToList();

        using GameStorage.Request db = session.GameStorage.Context();
        bool lastQuestFound = false;
        var completed = new HashSet<int>();
        foreach (IGrouping<int, QuestMetadata> chapterQuests in chapterQuestsGroups.OrderBy(q => q.Key)) {
            if (lastQuestFound) {
                break;
            }
            foreach (QuestMetadata metadata in chapterQuests.OrderBy(q => q.Id)) {
                // A held quest is completed like a new one (its job advance and chapter reward too), and the potion's
                // last quest stops the run whether it was held, done before or new: a held one skipped both, and the
                // run went on past a last quest already done.
                if (TryGetQuest(metadata.Id, out Quest? quest)) {
                    if (quest.State != QuestState.Completed) {
                        foreach (Quest.Condition condition in quest.Conditions.Values) {
                            condition.Counter = (int) condition.Metadata.Value;
                        }
                        quest.State = QuestState.Completed;
                        quest.CompletionCount++;
                        quest.EndTime = QuestRules.EndTimeOutsidePlay(quest.StartTime);
                        long existingOwnerId = metadata.Basic.Account > 0 ? session.AccountId : session.CharacterId;
                        db.SaveQuests(existingOwnerId, [quest]);
                        completed.Add(quest.Id);
                        TryJobAdvance(quest.Id);
                        CompleteChapter(quest.Id);
                    } else if (JobAdvancedBy(quest.Id) is { } job && session.Achievement.NeverCounted(ConditionType.subjob_change, (long) job)) {
                        // The quests are rows at once, the job comes with the potion's save: a stop in between gave the
                        // potion back with the job's quest completed, and the next potion passed it by. The awakening's
                        // trophy tells it from a character set back to its first job (CatchUpAwakening).
                        AdvanceJob(job);
                    }
                    if (quest.Id == lastQuest) {
                        lastQuestFound = true;
                        break;
                    }
                    continue;
                }

                if (metadata.Require.Job.Length > 0 && !metadata.Require.Job.Contains(session.Player.Value.Character.Job.Code())) {
                    continue;
                }

                long now = DateTime.Now.ToEpochSeconds();
                var epicQuest = new Quest(metadata) {
                    State = QuestState.Completed,
                    StartTime = now,
                    EndTime = QuestRules.EndTimeOutsidePlay(now),
                    CompletionCount = 1,
                    Track = true,
                };

                for (int i = 0; i < metadata.Conditions.Length; i++) {
                    epicQuest.Conditions.Add(i, new Quest.Condition(metadata.Conditions[i]));
                    epicQuest.Conditions[i].Counter = (int) epicQuest.Conditions[i].Metadata.Value;
                }

                long ownerId = metadata.Basic.Account > 0 ? session.AccountId : session.CharacterId;
                epicQuest = db.CreateQuest(ownerId, epicQuest);
                if (epicQuest == null) {
                    logger.Error("Failed to create quest entry {questId}", metadata.Id);
                    continue;
                }
                Add(epicQuest);
                completed.Add(epicQuest.Id);
                TryJobAdvance(epicQuest.Id);
                CompleteChapter(epicQuest.Id);

                if (epicQuest.Id == lastQuest) {
                    lastQuestFound = true;
                    break;
                }
            }
        }

        Load(includeAllianceMissions: false);
        // The fame board's lists (Quest 0x1F/0x20, questmanager_2.cpp:1145): a completed quest that opens them (the pick
        // methods' reloadOnComplete, 91000015 and 50101050 in KR, both epic quests a potion completes) makes them again,
        // as Complete does. Load skips them here so they are sent only when a completed quest opens them.
        if (completed.Count > 0 && session.TableMetadata.FameTable.PickMethods.Any(method => completed.Contains(method.ReloadOnComplete))) {
            LoadAllianceMissions();
        }
    }

    // Quest sub-type 18: the portal of a started quest, asked for again from the quest's NPC.
    public void ResummonPortal(int questId) {
        if (session.Field is null) return;
        TryGetQuest(questId, out Quest? quest);
        bool ownsPortal = session.Field.GetPortals().Any(portal => portal is FieldQuestPortal questPortal && questPortal.Owner == session.Player);
        if (!QuestRules.CanResummonPortal(quest?.State ?? QuestState.None, quest?.Metadata.SummonPortal != null,
                session.NpcScript?.Npc != null, ownsPortal)) {
            return;
        }
        SummonPortal(quest!);
    }

    private void SummonPortal(Quest quest) {
        if (session.Field is null) return;
        if (session.NpcScript?.Npc == null) {
            logger.Warning("Cannot summon quest portal for quest {QuestId}: No NPC script context", quest.Id);
            return;
        }

        FieldQuestPortal portal = session.Field.SpawnPortal(quest.Metadata.SummonPortal!, session.NpcScript.Npc, session.Player);
        session.Send(PortalPacket.Add(portal));
        // Quest mode 0x12 carries the request tick (m_requestTick, CQuestManager::OnQuest, client/ms2/questmanager_2.cpp:
        // 1125-1128; IsPortalSummonRequestActive, :1644-1651), while FieldPortal carries StartTick = requestTick +
        // QuestPortalSummonTime so the portal reveals when the summon window ends.
        session.Send(QuestPacket.SummonPortal(session.NpcScript.Npc.ObjectId, portal.Value.Id, portal.RequestTick.Truncate32()));
    }

    /// <summary>
    /// Only used for debugging purposes. Completes all quests in the chapter silently.
    /// </summary>
    /// <param name="chapterId"></param>
    public void DebugCompleteChapter(int chapterId) {
        using GameStorage.Request db = session.GameStorage.Context();
        IEnumerable<int> questIds = session.QuestMetadata.GetQuestsByChapter(chapterId).Select(q => q.Id);
        foreach (int questId in questIds) {
            if (TryGetQuest(questId, out Quest? quest)) {
                if (quest.State == QuestState.Completed) {
                    continue;
                }

                quest.State = QuestState.Completed;
                quest.CompletionCount++;
                quest.EndTime = QuestRules.EndTimeOutsidePlay(quest.StartTime);
            } else {
                if (!session.QuestMetadata.TryGet(questId, out QuestMetadata? metadata)) {
                    continue;
                }
                long now = DateTime.Now.ToEpochSeconds();
                var newQuest = new Quest(metadata) {
                    State = QuestState.Completed,
                    StartTime = now,
                    EndTime = QuestRules.EndTimeOutsidePlay(now),
                    CompletionCount = 1,
                    Track = true,
                };

                for (int i = 0; i < newQuest.Metadata.Conditions.Length; i++) {
                    newQuest.Conditions.Add(i, new Quest.Condition(newQuest.Metadata.Conditions[i]));
                    newQuest.Conditions[i].Counter = (int) newQuest.Conditions[i].Metadata.Value;
                }

                long ownerId = newQuest.Metadata.Basic.Account > 0 ? session.AccountId : session.CharacterId;
                newQuest = db.CreateQuest(ownerId, newQuest);
                if (newQuest == null) {
                    logger.Error("Failed to create quest entry {questId}", metadata.Id);
                    continue;
                }
                Add(newQuest);
            }
        }

        Load();
    }

    public void Save(GameStorage.Request db) {
        db.SaveQuests(session.AccountId, accountValues.Values);
        db.SaveQuests(session.CharacterId, characterValues.Values);
    }
}
