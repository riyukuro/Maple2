using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.Util;

public static class NpcTalkUtil {
    // maidUid: the maid of a maid npc (FieldNpc.MaidUid), for the maid conditions.
    public static ScriptState? GetInitialScriptType(GameSession session, ScriptStateType type, ScriptMetadata? metadata, int npcId, long maidUid = 0) {
        switch (type) {
            case ScriptStateType.Script:
                if (metadata is null) {
                    return null;
                }
                // Check if player meets the requirements for the job script.
                ScriptState? jobScriptState = metadata.States.Values.FirstOrDefault(state => state.Type == ScriptStateType.Job);
                if (jobScriptState != null) {
                    if (!session.ServerTableMetadata.JobConditionTable.Entries.TryGetValue(metadata.Id, out JobConditionMetadata? jobCondition)) {
                        return jobScriptState;
                    }
                    if (MeetsJobCondition(session, jobCondition)) {
                        return jobScriptState;
                    }
                }

                List<ScriptState> scriptStates = [];
                List<ScriptState> unconditioned = [];
                session.ServerTableMetadata.ScriptConditionTable.Entries.TryGetValue(metadata.Id, out Dictionary<int, ScriptConditionMetadata>? scriptConditions);
                // Check if player meets the requirements for each pick script.
                foreach (ScriptState scriptState in metadata.States.Values.Where(state => state.Pick)) {
                    if (scriptConditions == null) {
                        unconditioned.Add(scriptState);
                        continue;
                    }

                    if (scriptState.JobCondition != null &&
                        scriptState.JobCondition != JobCode.None &&
                        scriptState.JobCondition != session.Player.Value.Character.Job.Code()) {
                        continue;
                    }

                    if (!scriptConditions.TryGetValue(scriptState.Id, out ScriptConditionMetadata? scriptCondition)) {
                        unconditioned.Add(scriptState);
                        continue;
                    }

                    if (scriptCondition.ConditionCheck(session, maidUid)) {
                        scriptStates.Add(scriptState);
                    }
                }

                scriptStates = MaidRules.PickStates(maidUid != 0, scriptStates, unconditioned);
                return scriptStates.Count == 0 ? null : scriptStates[Random.Shared.Next(scriptStates.Count)];
            case ScriptStateType.Quest:
                return FirstQuestScriptState(session, TalkableQuests(session, npcId), npcId);
            case ScriptStateType.Select:
                if (metadata is null) {
                    return null;
                }
                List<ScriptState> selectScriptStates = [];
                session.ServerTableMetadata.ScriptConditionTable.Entries.TryGetValue(metadata.Id, out Dictionary<int, ScriptConditionMetadata>? selectScriptConditions);
                foreach (ScriptState scriptState in metadata.States.Values.Where(state => state.Type == ScriptStateType.Select)) {
                    if (selectScriptConditions == null) {
                        selectScriptStates.Add(scriptState);
                        continue;
                    }

                    if (!selectScriptConditions.TryGetValue(scriptState.Id, out ScriptConditionMetadata? scriptCondition)) {
                        selectScriptStates.Add(scriptState);
                        continue;
                    }

                    if (scriptCondition.ConditionCheck(session, maidUid)) {
                        selectScriptStates.Add(scriptState);
                    }
                }
                return selectScriptStates.Count == 0 ? null : selectScriptStates[Random.Shared.Next(selectScriptStates.Count)];
        }
        return null;
    }

    // An npc whose job is a window the client opens itself (CNpc::GetTalkUiId) has no Job state in its script: its
    // job condition row says when that window is offered. True when the npc has such a row and the player meets it.
    public static bool MeetsWindowJobCondition(GameSession session, int npcId) {
        return session.ServerTableMetadata.JobConditionTable.Entries.TryGetValue(npcId, out JobConditionMetadata? jobCondition)
               && MeetsJobCondition(session, jobCondition);
    }

    private static bool MeetsJobCondition(GameSession session, JobConditionMetadata jobCondition) {
        if (session.Field is null) return false;
        if (jobCondition.StartedQuestId > 0 &&
            (!session.Quest.TryGetQuest(jobCondition.StartedQuestId, out Quest? startedQuest) || startedQuest.State != QuestState.Started)) {
            return false;
        }

        if (jobCondition.CompletedQuestId > 0 &&
            (!session.Quest.TryGetQuest(jobCondition.CompletedQuestId, out Quest? completedQuest) || completedQuest.State != QuestState.Completed)) {
            return false;
        }

        if (jobCondition.JobCode != JobCode.None && session.Player.Value.Character.Job.Code() != jobCondition.JobCode) {
            return false;
        }

        // TODO: Maid checks

        if (jobCondition.BuffId > 0 && !session.Player.Buffs.HasBuff(jobCondition.BuffId)) {
            return false;
        }

        if (jobCondition.Mesos > 0 && session.Currency.Meso < jobCondition.Mesos) {
            return false;
        }

        if (jobCondition.Level > 0 && session.Player.Value.Character.Level < jobCondition.Level) {
            return false;
        }

        // TODO: Check if player is in home

        if (jobCondition.Guild && session.Player.Value.Character.GuildId == 0) {
            return false;
        }

        if (jobCondition.CompletedAchievement > 0 && !session.Achievement.HasAchievement(jobCondition.CompletedAchievement)) {
            return false;
        }

        // The client's birthday test (BirthdayRules): the account birthday falls in the current month.
        if (jobCondition.IsBirthday && !BirthdayRules.IsBirthdayMonth(session.Player.Value.Account.Birthday, DateTimeOffset.Now, TimeZoneInfo.Local)) {
            return false;
        }

        if (jobCondition.MapId > 0 && session.Field?.MapId != jobCondition.MapId) {
            return false;
        }

        if (jobCondition.DeathPenalty && session.Config.DeathPenaltyEndTick < session.Field.FieldTick) {
            return false;
        }

        return true;
    }

    public static bool MaidMatches(ScriptConditionMetadata.MaidData condition, Maid? maid, long now, int readyToPayDays) {
        return MaidRules.TimeMatches(condition.MoodTime, maid, m => m.MoodTime, now)
            && MaidRules.TimeMatches(condition.ClosenessTime, maid, m => m.AffinityTime, now)
            && MaidRules.ReadyToPayMatches(condition.ReadyToPay, maid, now, readyToPayDays)
            && MaidRules.DaysBeforeExpiredMatches(condition.DaysBeforeExpired, maid, now)
            && MaidRules.AffinityGradeMatches(condition.ClosenessRank, maid);
    }

    public static bool ConditionCheck(this ScriptConditionMetadata scriptCondition, GameSession session, long maidUid = 0) {
        if (session.Field is null) return false;
        // maid_auth: the talker owns the maid npc's maid.
        if (scriptCondition.Maid is { Authority: true } && !MaidRules.IsOwner(maidUid == 0 ? null : session.Field.GetMaid(maidUid), session.AccountId)) {
            return false;
        }
        // maid_expired: the contract of the npc's maid has ended, or not.
        if (scriptCondition.Maid is { Expired: not null } maidCondition && !MaidRules.ExpiredMatches(maidCondition.Expired,
                maidUid == 0 ? null : session.Field.GetMaid(maidUid), DateTimeOffset.UtcNow.ToUnixTimeSeconds())) {
            return false;
        }
        // maid_mood_time, maid_affinity_time, maid_ready_to_pay, maid_day_before_expired and maid_affinity_grade: the
        // talk times, contract and affinity level of the npc's maid (MaidRules).
        if (scriptCondition.Maid is { } maidData && !MaidMatches(maidData, maidUid == 0 ? null : session.Field.GetMaid(maidUid),
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(), session.ServerTableMetadata.ConstantsTable.MaidReadyToPay)) {
            return false;
        }
        if (scriptCondition.JobCode.Count > 0 && !scriptCondition.JobCode.Contains(session.Player.Value.Character.Job.Code())) {
            return false;
        }

        // The npcs of a wedding hall: the state of the ceremony and whether the talker is one of its couple.
        if (scriptCondition.Wedding is { } wedding && !WeddingCeremony.ScriptCondition(session.Field.Wedding, session.CharacterId,
                wedding.HallState.Key, wedding.HallState.Value, wedding.HallEntryType?.Key, wedding.HallEntryType?.Value ?? true)) {
            return false;
        }

        // weddingState, marriageDate and coolingOff: the talker's own marriage.
        if (scriptCondition.Wedding is { } marriage && (marriage.UserState != null || marriage.MarriageDays > 0 || !string.IsNullOrEmpty(marriage.CoolingOff))
            && !session.Marriage.ScriptCondition(marriage.UserState, marriage.MarriageDays, marriage.CoolingOff)) {
            return false;
        }

        // weddingHallBooking: whether the talker's marriage has a reserved hall.
        if (scriptCondition.Wedding is { HasReservation: not null } booking && !session.Marriage.HasReservation(booking.HasReservation)) {
            return false;
        }

        foreach ((int questId, bool started) in scriptCondition.QuestStarted) {
            session.Quest.TryGetQuest(questId, out Quest? quest);
            if (started && quest is not { State: QuestState.Started }) {
                return false;
            }

            if (!started && quest is { State: QuestState.Started }) {
                return false;
            }
        }

        foreach ((int questId, bool completed) in scriptCondition.QuestCompleted) {
            session.Quest.TryGetQuest(questId, out Quest? quest);
            if (completed && quest is not { State: QuestState.Completed }) {
                return false;
            }

            if (!completed && quest is { State: QuestState.Completed }) {
                return false;
            }
        }

        foreach ((ItemComponent itemComponent, bool has) in scriptCondition.Items) {
            IEnumerable<Item> items = session.Item.Inventory.Find(itemComponent.ItemId, itemComponent.Rarity);
            int itemSum = items.Sum(item => item.Amount);
            if (has && itemSum < itemComponent.Amount) {
                return false;
            }

            if (!has && itemSum >= itemComponent.Amount) {
                return false;
            }
        }

        if (scriptCondition.Buff.Key > 0) {
            if (scriptCondition.Buff.Value && !session.Player.Buffs.HasBuff(scriptCondition.Buff.Key)) {
                return false;
            }

            // buff="!id": the talker must not hold the buff, as the negated meso, level and trophy conditions.
            if (!scriptCondition.Buff.Value && session.Player.Buffs.HasBuff(scriptCondition.Buff.Key)) {
                return false;
            }
        }

        if (scriptCondition.Meso.Key > 0) {
            if (scriptCondition.Meso.Value && session.Currency.Meso < scriptCondition.Meso.Key) {
                return false;
            }

            if (!scriptCondition.Meso.Value && session.Currency.Meso >= scriptCondition.Meso.Key) {
                return false;
            }
        }

        if (scriptCondition.Level.Key > 0) {
            if (scriptCondition.Level.Value && session.Player.Value.Character.Level < scriptCondition.Level.Key) {
                return false;
            }

            if (!scriptCondition.Level.Value && session.Player.Value.Character.Level >= scriptCondition.Level.Key) {
                return false;
            }
        }

        if (scriptCondition.AchieveCompleted.Key > 0) {
            if (scriptCondition.AchieveCompleted.Value && !session.Achievement.HasAchievement(scriptCondition.AchieveCompleted.Key)) {
                return false;
            }

            if (!scriptCondition.AchieveCompleted.Value && session.Achievement.HasAchievement(scriptCondition.AchieveCompleted.Key)) {
                return false;
            }
        }

        if (scriptCondition.InGuild && session.Player.Value.Character.GuildId == 0) {
            return false;
        }

        if (scriptCondition.ReceivedRewardDungeonId > 0
            && !DungeonManager.RewardCondition(session.Dungeon.RewardCount(scriptCondition.ReceivedRewardDungeonId), 0, complete: false)) {
            return false;
        }

        if (scriptCondition.CompleteRewardDungeonId > 0) {
            int roomRewardCount = session.TableMetadata.DungeonRoomTable.Entries.TryGetValue(scriptCondition.CompleteRewardDungeonId, out DungeonRoomMetadata? room)
                ? room.Reward.Count : 0;
            if (!DungeonManager.RewardCondition(session.Dungeon.RewardCount(scriptCondition.CompleteRewardDungeonId), roomRewardCount, complete: true)) {
                return false;
            }
        }

        if (scriptCondition.DeathPenalty && session.Config.DeathPenaltyEndTick < session.Field.FieldTick) {
            return false;
        }

        return true;
    }

    // The quests an npc's talk lists (QuestPacket.Talk, Quest 1): those it offers now that have a talk for their
    // state. The client fills its talk's quest list in the order sent (CQuestManager::OnQuest mode 1,
    // questmanager_2.cpp:996-1003) and, with no pick menu, opens the first one's talk (UITalkManager::FindTalkScript,
    // uitalkcinematic.cpp:1953-1956, FindQuestTalk(m_ids[0])); a quest without a script row (10 in the KR data) or
    // without a state for its talk has no talk to open, and when it was the lowest id it hid every other quest.
    public static SortedDictionary<int, QuestMetadata> TalkableQuests(GameSession session, int npcId) {
        var result = new SortedDictionary<int, QuestMetadata>();
        foreach ((int questId, QuestMetadata quest) in session.Quest.GetAvailableQuests(npcId)) {
            if (session.ScriptMetadata.TryGet(questId, out ScriptMetadata? script) && GetQuestScriptState(session, script, npcId) != null) {
                result.Add(questId, quest);
            }
        }
        return result;
    }

    public static ScriptState? FirstQuestScriptState(GameSession session, SortedDictionary<int, QuestMetadata> quests, int npcId) {
        if (quests.Count == 0 || !session.ScriptMetadata.TryGet(quests.Keys.Min(), out ScriptMetadata? questMetadata)) {
            return null;
        }
        return GetQuestScriptState(session, questMetadata, npcId);
    }

    public static ScriptState? GetQuestScriptState(GameSession session, ScriptMetadata? scriptMetadata, int npcId) {
        if (scriptMetadata is null) {
            return null;
        }
        session.Quest.TryGetQuest(scriptMetadata.Id, out Quest? quest);
        // An event quest held from another run of its term starts again (QuestManager.Start, GetAvailableQuests), so
        // its talk is the start talk, as for a quest whose repeat allows it.
        int stateBase = QuestRules.TalkStateBase(quest?.State,
            quest != null && (QuestManager.CanStartAgain(quest) || session.Quest.HeldFromAnotherTerm(quest)),
            quest != null && session.Quest.CanComplete(quest), quest != null && quest.Metadata.Basic.CompleteNpc == npcId);
        return stateBase == 0 ? null : FirstQuestState(scriptMetadata.States, stateBase, session.Player.Value.Character.Job.Code());
    }

    // The script a quest's talk opens with in a tier (100 start, 200 progress, 300 complete, each to + 99): the one whose
    // jobCondition is the player's job, else the tier's first. The client's own lookup has the rule (talkscript.cpp,
    // 0x140855ed0) and no caller, so the server applies it. 35 scripts of 21 quests carry a jobCondition, in the KR and
    // the GMS2 data: 40002793 (the second job advancement) has one complete talk for each job, 300 to 392. null when the
    // tier has no script.
    public static ScriptState? FirstQuestState(IReadOnlyDictionary<int, ScriptState> states, int stateBase, JobCode job) {
        ScriptState? first = null;
        ScriptState? own = null;
        foreach (ScriptState state in states.Values) {
            if (state.Id < stateBase || state.Id >= stateBase + 100) {
                continue;
            }
            if (first == null || state.Id < first.Id) {
                first = state;
            }
            if (state.JobCondition is { } condition && condition != JobCode.None && condition == job && (own == null || state.Id < own.Id)) {
                own = state;
            }
        }
        return own ?? first;
    }
}
