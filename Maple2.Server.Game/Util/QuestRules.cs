using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;

namespace Maple2.Server.Game.Util;

public static class QuestRules {
    // The fame and mastery grades a quest needs (CQuestManagerCommon::CanAcceptQuest, questdata.cpp:576): with an
    // alliance and a fame grade, the alliance's grade (vfunc_o10_13: GetGradeByPoint of GetFamePoints) must reach
    // it; with a mastery type and grade, the mastery's grade (vfunc_o10_14: CMasteryTable::Grade of GetMastery) must
    // reach it. Either half with a 0 checks nothing. The KritiasExped alliance missions are spread over fame grades
    // 1 to 5, so a mission above the player's grade is one the client will not accept.
    public static bool MeetsGrades(QuestMetadataRequire require, Func<AllianceType, int> fameGrade, Func<MasteryType, int> masteryGrade) {
        if (require.FameAlliance != AllianceType.AnyFaction && require.FameGrade != 0 && fameGrade(require.FameAlliance) < require.FameGrade) {
            return false;
        }
        return require.MasteryType == MasteryType.Unknown || require.MasteryGrade == 0 || masteryGrade(require.MasteryType) >= require.MasteryGrade;
    }

    // require achievement and achievementGrade (CanAcceptQuest, questdata.cpp:538): grade 0 needs the achievement
    // completed (vfunc_o10_1, questmanager_2.cpp:398: state 3), a grade needs that grade cleared
    // (CAchieveManager::IsGradeCleared, achievemanager.cpp:418: a completed achievement at or past the grade, one in
    // progress past it). The grade is the one the server sends as the achievement's current grade. A started
    // achievement alone is not enough. unreqAchievement refuses when its grade is cleared by the same test (:548).
    public static bool AchievementCleared(Achievement? achievement, int grade) {
        if (achievement == null) {
            return false;
        }
        if (grade == 0) {
            return achievement.Completed;
        }
        return achievement.Completed ? achievement.CurrentGrade >= grade : achievement.CurrentGrade > grade;
    }

    // A job-limited reward row (essentialJobItem) is given when the item recommends the job, as the client shows it
    // (ItemLimit::IsJobRecommended, itemdatastruct.cpp): an item without recommended jobs (the server pack writes 0 for
    // all jobs) goes to every job, and the beginner (job 1) is taken as a knight (10).
    public static bool IsRewardForJob(JobCode[] recommends, JobCode job) {
        if (recommends.Length == 0 || recommends.Contains(JobCode.None)) {
            return true;
        }
        return recommends.Contains(job == JobCode.Newbie ? JobCode.Knight : job);
    }

    // require guildNpcLevel (CanAcceptQuest, questdata.cpp:569): with a level, the player must be in a guild
    // (vfunc_o10_9) whose quest npc (CGuildInfo::GetNpcLevel(6), 0 without one) is at exactly that level; the guild
    // dailies and weeklies of level 1 and of level 2 are separate groups, so a level-2 guild takes only the latter.
    public static bool MeetsGuildNpcLevel(int required, bool inGuild, int questNpcLevel) =>
        required == 0 || inGuild && questNpcLevel == required;

    // require subJob (CanAcceptQuest, questdata.cpp:476): the player's job (PC::GetSubJob, the Job value, 101 a
    // first-awakened knight) must be listed; no list accepts any job.
    // The field mission's own field, as the client's quest tracker counts it (CQuestCommon::FUN_140744b90): the first
    // progress map, or a field whose outdoor parent (CFieldMetaTable::GetParentField, one per field) is the first
    // progress map.
    public static bool FieldMissionTracked(int[] progressMaps, int mapId, IReadOnlyDictionary<int, int>? indoorParents) {
        if (progressMaps.Length == 0) return false;
        int want = progressMaps[0];
        return want == mapId || (indoorParents != null && indoorParents.TryGetValue(mapId, out int parent) && parent == want);
    }

    public static bool MeetsSubJob(int[]? subJobs, Job job) => subJobs == null || subJobs.Contains((int) job);

    // require guildLevel (questdata.cpp:553): -1 checks nothing; 0 needs no guild; a level needs a guild of at least
    // that level (CGuildXmlData::GetLevelByExp of the guild's experience).
    public static bool MeetsGuildLevel(int required, bool inGuild, int guildLevel) => required switch {
        -1 => true,
        0 => !inGuild,
        _ => inGuild && guildLevel >= required,
    };

    // require mentor and mentee (questdata.cpp:605-608): the mentoring role (CMentoringManager::FUN_140b71580, the
    // player's role, the MentorRole the server sends in Mentor 1 and 3) must be 5 for mentor and 2 for mentee.
    public static bool MeetsMentoring(bool mentor, bool mentee, int role) => (!mentor || role == 5) && (!mentee || role == 2);

    // require vip (questdata.cpp:609): premium time must be left (PC::IsVip, its end time after the server time).
    public static bool MeetsVip(bool vip, long premiumEndSeconds, long nowSeconds) => !vip || premiumEndSeconds > nowSeconds;

    // require equipment (questdata.cpp:611): at least one listed item among the worn items (FUN_1416d3af0 counts the
    // distinct listed ids worn, as equip_exist does).
    public static bool WearsAny(int[]? equipment, IEnumerable<int> wornItemIds) => equipment == null || wornItemIds.Any(equipment.Contains);

    // require dayOfWeek (vfunc_o10_21, questdata.cpp:342): the CMsTime weekday (GetDayOfWeek, tm_wday + 1: 1 is
    // Sunday) of the local time must be listed; no list accepts any day.
    public static bool OnWeekday(int[]? weekdays, DateTime now) =>
        weekdays == null || weekdays.Contains((int) now.DayOfWeek + 1);

    // Quest type 6 (guild; vfunc_o10_21, questdata.cpp:398-413): a daily guild quest (repeat 2) is accepted a day
    // after the player joined the guild, a weekly one (repeat 3) seven days after; the join time is 0 out of a guild.
    public static bool GuildJoinWaitOver(QuestMetadataBasic basic, long joinTime, long now) =>
        basic.Type != QuestType.GuildQuest || basic.Repeat switch {
            2 => now >= joinTime + 86400,
            3 => now >= joinTime + 7 * 86400,
            _ => true,
        };

    // Whether the stored accept reward grant covers a start at this completion count: a grant of the same count (an
    // abandon keeps it), for a daily or weekly quest (repeat 2, 3) one of the same day or week, as CanStartAgain counts
    // them, and for an event quest (term: its running term tag) one from the same run of the term.
    public static bool AcceptRewardGiven((int CompletionCount, long GrantTime)? grant, int completionCount, TermTagTable.Entry? term,
                                         int repeat, int resetWeekday, DateTime now) {
        if (grant is not { } given || given.CompletionCount != completionCount) {
            return false;
        }
        if (repeat is 2 or 3 && CanStartAgain(repeat, resetWeekday, given.GrantTime, now)) {
            return false;
        }
        return term == null || TermTagState.Running(term, given.GrantTime);
    }

    // How many of an accept item a start that gives no accept items again (AcceptRewardGiven) still gives: what the
    // player lacks of the item, up to the accept reward's own amount, when a condition of the quest asks for it
    // (HeldItem). The player may have thrown it away, and the quest could not be completed without it.
    public static int MissingAcceptItem(IEnumerable<ConditionMetadata> conditions, int itemId, int amount, long held) {
        long needed = conditions.Where(condition => HeldItem(condition) == itemId).Select(condition => condition.Value).DefaultIfEmpty(0).Max();
        return (int) Math.Clamp(needed - held, 0, amount);
    }

    // A completed quest that may be started again, the client's own rule (CQuestManagerCommon::vfunc_o10_21,
    // commonfiles/questdata.cpp:376): repeat 0 never; 2 (daily) not on the calendar day the quest was last
    // started; 3 (weekly) not before the start of the reset weekday after the last start (NextWeekdayStart,
    // timeutil.cpp:403); any other repeat at once. Times are local, as the client's CMsTime.
    public static bool CanStartAgain(int repeat, int resetWeekday, long startTime, DateTime now) {
        DateTime start = DateTimeOffset.FromUnixTimeSeconds(startTime).LocalDateTime;
        return repeat switch {
            0 => false,
            2 => start.Date != now.Date,
            3 => now >= NextWeekdayStart(resetWeekday, start),
            _ => true,
        };
    }

    // A quest completed by a level potion or a GM's chapter command, which counts nothing for trophies or quests, is
    // stamped as ended one second after its start: the rows need no column of their own, and those stored before are
    // told apart as well (a quest the character did not hold was always stamped so).
    public static long EndTimeOutsidePlay(long startTime) => startTime + 1;

    public static bool CompletedOutsidePlay(Quest quest) =>
        quest.CompletionCount <= 1 && quest.EndTime == EndTimeOutsidePlay(quest.StartTime);

    // The quests done once that ended together with at least this many: each within a second of the one before it.
    private const int BulkCompletions = 5;

    // The completed quests that say nothing about what play counted: those stamped so (CompletedOutsidePlay), and those
    // of a bulk completion. Before that stamp was given to quests the character held, a level potion or a GM's chapter
    // command ended them all at its own time, 7 to 127 in the same second or two in the rows seen; play completed three
    // together at most (field missions that share a condition). Quests that play did complete in such a number together
    // are left out too: nothing is made up for them, as before.
    public static HashSet<int> NotFromPlay(IEnumerable<Quest> quests) {
        var found = new HashSet<int>();
        var together = new List<Quest>();
        foreach (Quest quest in quests.Where(quest => quest.State == QuestState.Completed).OrderBy(quest => quest.EndTime)) {
            if (CompletedOutsidePlay(quest)) {
                found.Add(quest.Id);
            }
            if (quest.Metadata.Basic.Repeat != 0) {
                continue;
            }
            if (together.Count > 0 && quest.EndTime - together[^1].EndTime > 1) {
                EndRun();
            }
            together.Add(quest);
        }
        EndRun();
        return found;

        void EndRun() {
            if (together.Count >= BulkCompletions) {
                found.UnionWith(together.Select(quest => quest.Id));
            }
            together.Clear();
        }
    }

    // A completed quest counts for quest_daily when it is a daily quest (repeat 2): every quest the quest_daily rows
    // list is one, and the row's codes pick which.
    public static bool CountsAsDaily(QuestMetadataBasic basic) => basic.Repeat == 2;

    // A completed quest counts for repeat_quest_clear when it can be done again (repeat 2 daily, 3 weekly, or any other
    // value above 0): the NA stamp event rows name the guild daily quests (73000001-73000040, repeat 2) and weekly quests
    // (73000050-73000059, repeat 3) as the code.
    public static bool CountsAsRepeat(QuestMetadataBasic basic) => basic.Repeat != 0;

    // A completed quest counts for quest_guide when it is a daily mission (type 3, the navigator's guide missions):
    // the quest_guide rows have no codes and read "complete a daily mission" (74000017, achievement 22300047).
    public static bool CountsAsGuide(QuestMetadataBasic basic) => basic.Type == QuestType.DailyMission;

    // A completed alliance quest (type 9) counts for quest_alliance with its alliance as the code: the rows read
    // "complete a Maple Alliance mission" with code 2 (the drill 93000188), and the code is the alliance id (1 to 8).
    public static bool CountsAsAllianceMission(QuestMetadataBasic basic) =>
        basic.Type == QuestType.AllianceQuest && basic.Alliance != AllianceType.AnyFaction;

    // A completed alliance quest of a rank also counts for quest_alliance_by_grade, with the rank's letter as the code
    // and the alliance as the target: the rows read "complete N D Rank missions" with code D and targets 1 to 5
    // (22500034), Kritias 6 to 8 (22501017) and Georg 9 (22501045). The quest XML gives the rank as that letter and
    // the ingest stores its index (S 0, A 1, B 2, C 3, D 4, none 5); each trophy counts its own rank only.
    public static string? AllianceRankLetter(QuestMetadataBasic basic) {
        if (basic.Type != QuestType.AllianceQuest || basic.Alliance == AllianceType.AnyFaction) {
            return null;
        }
        return basic.Rank switch {
            0 => "S",
            1 => "A",
            2 => "B",
            3 => "C",
            4 => "D",
            _ => null,
        };
    }

    // A completed field quest (type 8) of an alliance counts for quest_field with its alliance as the code: the rows
    // read "complete a Maple Alliance field mission" with code 2 (93000159).
    public static bool CountsAsAllianceFieldMission(QuestMetadataBasic basic) =>
        basic.Type == QuestType.FieldQuest && basic.Alliance != AllianceType.AnyFaction;

    // Quest 7 (Expired): the client sends it for a quest in progress whose end time has come, and a quest has an end
    // time only with a reset weekday, a duration or an event tag (FUN_14074b090, CQuestManager::FUN_1416d3010,
    // questmanager_2.cpp:2157). Anything else, a completed quest above all, stays: its row is what keeps a repeat
    // quest from being started and rewarded again in the same period.
    public static bool CanExpire(QuestMetadataBasic basic, QuestState state) {
        return state == QuestState.Started
               && (basic.ResetWeekday != 0 || basic.DurationMinutes != 0 || !string.IsNullOrEmpty(basic.EventTag));
    }

    // The first state range of a quest's talk script at an npc: 100 the accept talk (a quest not held, or a completed
    // one that can be started again), 200 the talk of a started quest, 300 the complete talk, only at the quest's
    // complete npc once every condition is met (KMS2 sends a 200 state with the close button for a quest still in
    // progress); 0 none.
    public static int TalkStateBase(QuestState? held, bool canStartAgain, bool conditionsMet, bool atCompleteNpc) {
        return held switch {
            null or QuestState.None => 100,
            QuestState.Started => conditionsMet && atCompleteNpc ? 300 : 200,
            QuestState.Completed => canStartAgain ? 100 : 0,
            _ => 0,
        };
    }

    // Quest 4 (Complete) names the talk's npc, or none from the popup talk. With an npc: it is on the field and is the
    // quest's complete npc. Without one: the quest is completed remotely or has no complete npc (KMS2: 8 remote
    // quests and 2 without an npc among the 10 requests with none). A remote completion that names a field
    // (remoteComplete requireField, 22 quests) is taken on that field only: the client offers it only in exactly that
    // field (CStoryQuest::FUN_14180fc80, client/ms2/stringtable.cpp:334-338). One with requireDungeonClear (3 KMS2
    // quests) also needs a dungeon or mini game result shown on this field since its entry (dungeonResult,
    // QuestManager.DungeonResultMarked; the same function, :342-345).
    // A named npc must be the quest's complete npc: the talk's complete page (state 300) is offered only at it
    // (TalkStateBase), so a quest without a complete npc is never completed from an npc talk; any npc of the field
    // passed for one and skipped its remote field and dungeon gates. Without an npc, a quest without a complete npc
    // and without a remote completion is not one of the types the client claims on their own pages (Quest 0x18 daily
    // and level-up guide, 0x1b event missions, 0x1d mentoring, 0x27 wedding; the alliance window, the field mission
    // count): the popup talk sends Quest 4 with no npc only for a field quest or a remote completion
    // (UIPopupNpcTalkDialog, uipopupnpctalkdialog.cpp:127-135, 156-175).
    public static bool CanCompleteAt(QuestMetadata metadata, bool named, int npcId, int mapId, bool dungeonResult) {
        if (named) {
            return npcId != 0 && metadata.Basic.CompleteNpc != 0 && metadata.Basic.CompleteNpc == npcId;
        }
        if (metadata.RemoteComplete.Type != QuestRemoteType.None) {
            return (metadata.RemoteComplete.MapId == 0 || metadata.RemoteComplete.MapId == mapId) &&
                (!metadata.RemoteComplete.RequireDungeonClear || dungeonResult);
        }
        return metadata.Basic.CompleteNpc == 0 && metadata.Basic.Type is not (QuestType.DailyMission or QuestType.FieldMission
            or QuestType.EventMission or QuestType.MentoringMission or QuestType.AllianceQuest or QuestType.WeddingMission);
    }

    // CQuestCommon::GetEndTime (questdata.cpp:253), in epoch seconds: a reset weekday gives the start of that weekday
    // after the start, else a duration the start plus its minutes (a quest not started counts from now); an event tag
    // gives the end of its term (the term tag of that name), 0 when the term is gone or the quest was started outside it;
    // with both, the earlier one.
    public static long EndTime(QuestMetadataBasic basic, long startTime, long now, (long Start, long End)? term) {
        long period = 0;
        long start = startTime != 0 ? startTime : now;
        if (basic.ResetWeekday != 0) {
            DateTime local = DateTimeOffset.FromUnixTimeSeconds(start).LocalDateTime;
            period = new DateTimeOffset(NextWeekdayStart(basic.ResetWeekday, local)).ToUnixTimeSeconds();
        } else if (basic.DurationMinutes != 0) {
            period = start + basic.DurationMinutes * 60L;
        }
        long eventEnd = 0;
        if (!string.IsNullOrEmpty(basic.EventTag)) {
            if (term is not { } t) {
                return 0;
            }
            if (startTime != 0 && !(t.Start <= startTime && startTime < t.End)) {
                return 0;
            }
            eventEnd = t.End;
        }
        if (period != 0 && eventEnd != 0) {
            return Math.Min(period, eventEnd);
        }
        return period != 0 ? period : eventEnd;
    }

    // CQuestCommon::IsExpired (questdata.cpp:241): a quest with an end time (CanExpire's fields) whose end has come.
    // The shared completion check (FUN_140746ba0, questdata.cpp:653) refuses such a quest with invalid_date (4)
    // before it looks at the state or the conditions.
    public static bool IsExpired(QuestMetadataBasic basic, long startTime, long now, (long Start, long End)? term) {
        if (basic.ResetWeekday == 0 && basic.DurationMinutes == 0 && string.IsNullOrEmpty(basic.EventTag)) {
            return false;
        }
        return now >= EndTime(basic, startTime, now, term);
    }

    // Quest 2 (Abandon): a forfeitable quest known to the played client that is not completed, for the same reason.
    public static bool CanForfeit(QuestMetadataBasic basic, QuestState state) {
        return basic.Forfeitable && state != QuestState.Completed && PlayedClientQuests.Known(basic);
    }

    // NextWeekdayStart: the start of the next day with this weekday (1 sun .. 7 sat) after the day of the time; the
    // same weekday gives a week later.
    public static DateTime NextWeekdayStart(int weekday, DateTime time) {
        int dayOfWeek = (int) time.DayOfWeek + 1;
        int delta = dayOfWeek < weekday ? weekday - dayOfWeek : 7 - (dayOfWeek - weekday);
        return time.Date.AddDays(delta);
    }

    // The stored quests a condition of this type can move on: not completed, with such a condition, and known to
    // the played client (PlayedClientQuests). The client would get an update for a quest it never loaded otherwise.
    // A list of its own: an update can complete a quest and start the next one, which changes the quests given.
    public static IEnumerable<Quest> UpdateCandidates(IEnumerable<Quest> quests, ConditionType type) =>
        quests.Where(quest => quest.State != QuestState.Completed && PlayedClientQuests.Known(quest.Metadata.Basic)
                              && quest.Conditions.Values.Any(condition => condition.Metadata.Type == type)).ToList();

    // item_exist (and item_inven, which only 90000794 uses, in KR): the client's progress is the count of the item the
    // player holds (CQuestManager::UpdateQuestProgress counts the item's inventory tab, the first code only), not a count
    // of pickups; it keeps no progress the server sends for them. The item counted, or 0 for other conditions.
    public static int HeldItem(ConditionMetadata metadata) =>
        metadata is { Type: ConditionType.item_exist or ConditionType.item_inven, Codes.Integers: [var item, ..] } ? item : 0;

    // The items a completion takes: those of the item_exist conditions, each by its condition's value, in the order of
    // the conditions. An item two conditions name (none does) is taken once, by the larger value, as one held count
    // meets both. A pet is never taken: 90000794 (the only quest that asks for one, 61000002) has item_exist in NA and
    // item_inven, which takes nothing, in KR, and no completion of it is known. Chosen here: the player's pet, which may
    // be a raised one, stays in both.
    public static List<(int ItemId, int Amount)> ItemsTaken(IEnumerable<ConditionMetadata> conditions) =>
        conditions.Where(condition => condition.Type == ConditionType.item_exist && HeldItem(condition) != 0 && condition.Value > 0
                                         && !new ItemType(HeldItem(condition)).IsPet)
            .GroupBy(HeldItem)
            .Select(group => (group.Key, (int) Math.Min(int.MaxValue, group.Max(condition => condition.Value))))
            .ToList();

    // meso_donation (the funding quests 93000073, 93000139-93000142): the client's progress is the meso the player
    // has (CQuestManager::UpdateQuestProgress case 0x49 reads the character's meso), up or down.
    public static bool HeldMeso(ConditionMetadata metadata) => metadata.Type == ConditionType.meso_donation;

    // equip_exist (the event quests 95000000-95000008): the client's progress is the count of distinct listed item
    // ids among the worn items (CQuestManager::FUN_1416d3af0 over CEquipment::CollectShownItems, which takes each
    // worn item once, from the first slot it fills).
    public static bool HeldEquip(ConditionMetadata metadata) =>
        metadata is { Type: ConditionType.equip_exist, Codes.Integers.Length: > 0 };

    // The conditions whose progress the client counts itself from what the player has, not from events.
    public static bool IsHeldCount(ConditionMetadata metadata) => HeldItem(metadata) != 0 || HeldMeso(metadata) || HeldEquip(metadata);

    // The distinct listed item ids among the worn item ids (0 for a condition without codes). The client also skips
    // a worn item whose item-stream flag after the glamour forge count is set (CItem::FUN_140529620, meaning not
    // known); the server always writes it false, so every worn listed item counts.
    public static int EquippedCount(ConditionMetadata metadata, IEnumerable<int> wornItemIds) {
        if (metadata.Codes?.Integers is not { Length: > 0 } listed) {
            return 0;
        }
        return wornItemIds.Where(listed.Contains).Distinct().Count();
    }

    // The counter for a held count: the count up to the condition's value.
    public static int HeldCounter(ConditionMetadata metadata, long held) => (int) Math.Clamp(held, 0, metadata.Value);

    // A level condition moves only on a level-up (ExperienceManager.LevelUp sends the new level), so a quest started
    // at or above its level target waited for the next level-up and never came due at the top level. The start counts
    // the current level once the same way (ConditionUtil level: level >= a target value). Conditions with codes or a
    // party count are left to the level-up. True when a counter moved.
    public static bool CountLevelAtStart(IEnumerable<Quest.Condition> conditions, int level) {
        bool changed = false;
        foreach (Quest.Condition condition in conditions) {
            ConditionMetadata metadata = condition.Metadata;
            if (metadata.Type != ConditionType.level || condition.Counter >= metadata.Value) {
                continue;
            }
            if (metadata.Codes != null || metadata.PartyCount > 0 || metadata.GuildPartyCount > 0) {
                continue;
            }
            if (metadata.Target?.Integers is not { } targets || !targets.Any(value => level >= value)) {
                continue;
            }

            condition.Counter = (int) Math.Min(metadata.Value, condition.Counter + 1L);
            changed = true;
        }

        return changed;
    }

    // A "map" condition moves only on a field entry (GameSession.EntryConditions), so a quest started inside the map
    // it names (the client's own auto start of 10003456 at a login inside 52100305, an npc's quest naming the npc's
    // map) stayed 0 until the player left and came back. The client shows the server's counts only (CQuest::DecodeStart,
    // questmanager_1.cpp:389, sets each sent count; nothing in the client counts a map condition), and no retail start on
    // record is such a start, so the order is chosen: the start counts the current field's entry once, as the entry would have.
    // inMap says whether a condition matches the map the entry counted (ConditionUtil.Check with that map as the
    // code), so the code and party rules are the entry's. True when a counter moved.
    public static bool CountMapAtStart(IEnumerable<Quest.Condition> conditions, Func<ConditionMetadata, bool> inMap) {
        bool changed = false;
        foreach (Quest.Condition condition in conditions) {
            ConditionMetadata metadata = condition.Metadata;
            if (metadata.Type != ConditionType.map || condition.Counter >= metadata.Value || !inMap(metadata)) {
                continue;
            }

            condition.Counter = (int) Math.Min(metadata.Value, condition.Counter + 1L);
            changed = true;
        }

        return changed;
    }

    // Quest 0x18 (remote complete): the claim button of the daily mission page and the level guide
    // (uidailymissiondialog.cpp:321, uilevelupguidedialog.cpp:380). The client sends it only for a quest it holds as
    // started with every counter at its goal, so a refusal means the two disagree; the server says why in its log.
    public enum RemoteClaim {
        Done,
        NoMetadata,
        NotHeld,
        Completed,
        NotListed,
        NotInClient,
        Unmet,
        ItemsMissing,
        InventoryFull,
    }

    // The quests a page may claim with its mode; any other quest is completed at its npc (Quest 4), so a claim for it
    // is one no page shows.
    // - 0x18: daily missions (type 3) only: the daily mission page's tabs and level guide (RefreshRecommendList,
    //   RefreshLevelGuide: held type-3 quests) and the level-up guide (CollectType3QuestsByGuideType 1 and 2).
    // - 0x1b: the quests of a running level-up package (UILevelUpPackageDialog, CGameRule::GetLevelUpPackageIds: the
    //   event's comma list) or time run (UITimeRunEventDialog, TimeRunEventContext's quests).
    // - 0x1d: the mentoring mission page's quests, the running ReturnUser season's quest ids
    //   (UIMentoringMissionPage::GetMissionIds, CGameEventValueMentoring::GetIds).
    // - 0x27: the wedding mission page's quests, the held type-10 quests (UIWeddingPageMission::UpdateQuestList,
    //   CQuestManager m_quests110).
    public const byte RemoteCompleteMode = 0x18;
    public const byte EventClaimMode = 0x1b;
    public const byte MentoringClaimMode = 0x1d;
    public const byte WeddingClaimMode = 0x27;

    public static bool RemoteClaimListed(byte mode, int questId, QuestType type, IEnumerable<GameEventData> running) => mode switch {
        RemoteCompleteMode => type == QuestType.DailyMission,
        EventClaimMode => running.Any(data => data switch {
            LevelUpPackage package => PackageQuestIds(package).Contains(questId),
            TimeRunEvent timeRun => timeRun.Quests.Any(quest => quest.Id == questId),
            _ => false,
        }),
        MentoringClaimMode => running.OfType<ReturnUser>().Any(season => season.QuestIds.Contains(questId)),
        WeddingClaimMode => type == QuestType.WeddingMission,
        _ => false,
    };

    // The event types whose quest lists the claims of 0x1b and 0x1d read.
    public static readonly GameEventType[] ClaimListEvents = [GameEventType.LevelUpPackage, GameEventType.TimeRunEvent, GameEventType.ReturnUser];

    // The level-up package's ids as CGameRule::SetLevelUpPackage splits them (on ",").
    public static IEnumerable<int> PackageQuestIds(LevelUpPackage package) =>
        package.QuestIds.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(id => int.TryParse(id, out int questId) ? questId : 0)
            .Where(questId => questId != 0);

    public static RemoteClaim RemoteClaimCheck(bool hasMetadata, Quest? held, bool knownToClient, bool conditionsMet, bool listed = true) {
        if (held == null) {
            return hasMetadata ? RemoteClaim.NotHeld : RemoteClaim.NoMetadata;
        }
        if (held.State == QuestState.Completed) {
            return RemoteClaim.Completed;
        }
        if (!listed) {
            return RemoteClaim.NotListed;
        }
        if (!knownToClient) {
            return RemoteClaim.NotInClient;
        }
        return conditionsMet ? RemoteClaim.Done : RemoteClaim.Unmet;
    }

    // The answer of a refused claim: Quest mode 0 with error 2, "failed to complete the quest" (string 0x5ef,
    // CQuestManager::ShowQuestErrorMessage, questmanager_2.cpp:1187). A full inventory has its own answer already
    // (ItemInventory s_err_inventory from QuestManager.Complete), and a claim of a quest just completed is a second
    // click before the Complete packet came, which needs no box. Complete answers missing items itself too, with the same
    // text.
    public static bool AnswersRefusal(RemoteClaim claim) =>
        claim is not (RemoteClaim.Done or RemoteClaim.InventoryFull or RemoteClaim.ItemsMissing or RemoteClaim.Completed);

    // The quests the client asks to start by itself (Quest, sub-type 8) when it enters a field: a quest that is
    // not an exploration quest, starts by itself and is not locked, or an exploration quest whose first
    // progress map is the field the player is in. CQuestManagerCommon::FUN_140746e60 (questdata.cpp:673) drops
    // a field quest (8) and a wedding mission (10) from the list, and a daily mission (3) whose guideType is
    // not 1 (level): KR has 10 level_boost daily missions and one field quest that start by themselves.
    public static bool ClientStartsItself(QuestType type, bool autoStart, bool locked, int[]? progressMaps, int mapId, int guideType = 1) {
        switch (type) {
            case QuestType.FieldMission:
                return progressMaps is { Length: > 0 } && progressMaps[0] == mapId;
            case QuestType.FieldQuest:
            case QuestType.WeddingMission:
                return false;
            case QuestType.DailyMission when guideType != 1:
                return false;
        }

        return autoStart && !locked;
    }

    // Quest sub-type 18 (the client sends it when the talk of a quest in progress ends and the quest has a
    // summonPortal): the portal is made again only for a started quest that has one, while the player is in
    // a talk with an NPC, and while no quest portal of theirs is still up in the field.
    public static bool CanResummonPortal(QuestState state, bool hasSummonPortal, bool inNpcTalk, bool ownsLivePortal) {
        return state == QuestState.Started && hasSummonPortal && inNpcTalk && !ownsLivePortal;
    }

    // Quest sub-type 19 (CQuestCommon::FUN_140744670, questdata.cpp:221, is the client's own gate): the
    // player goes back to the hidden field of a quest only when the quest is started, its data has
    // useReEntryHiddenMap, its first progress map is set and is not the field the player is in, and the
    // player is alive.
    public static bool CanReEnterHiddenMap(QuestState state, bool useReEntryHiddenMap, int[]? progressMaps, int mapId, bool isDead) {
        return state == QuestState.Started && useReEntryHiddenMap && !isDead
               && progressMaps is { Length: > 0 } && progressMaps[0] != 0 && progressMaps[0] != mapId;
    }

    // A quest's hidden field can be entered only when the data has the field and the played client has it too: a field
    // with no map row cannot be loaded (`Loading invalid Map`), and one the played client lacks is closed on every
    // way in. Either move would end in the client's field error box, so the re-entry button does nothing instead.
    public static bool HiddenMapEnterable(bool inMetadata, bool notInPlayedClient) => inMetadata && !notInPlayedClient;

    // What a user_find condition (type 286) tests about the player that was found. The client fills the same
    // values in CQuest::CheckUserFind (questmanager_1.cpp:169): job group, level, gender of both players,
    // title, ride and the ids of the shown equipment.
    public readonly record struct FoundUser(int JobCode, int Level, int Gender, int FinderGender, int TitleId, int RideId, IReadOnlyCollection<int> EquipItemIds);

    // The target of a user_find condition is a dictionary, stored as the comma-split pieces of
    // "dict:{key:value,key:value}". Null when the pieces are not such a dictionary.
    public static Dictionary<string, string>? ParseDict(string[]? strings) {
        if (strings is not { Length: > 0 }) {
            return null;
        }

        string text = string.Join(",", strings).Trim();
        if (!text.StartsWith("dict:{") || !text.EndsWith('}')) {
            return null;
        }

        var result = new Dictionary<string, string>();
        foreach (string piece in text["dict:{".Length..^1].Split(',', StringSplitOptions.RemoveEmptyEntries)) {
            int colon = piece.IndexOf(':');
            if (colon <= 0) {
                return null;
            }
            result[piece[..colon].Trim()] = piece[(colon + 1)..].Trim();
        }
        return result;
    }

    // CQuestConditionCheckerUserFind::Check (conditionutil.cpp:1003): every key of the dictionary that has a
    // test must pass; a key without a test is skipped; no dictionary fails.
    public static bool MatchesUserFind(string[]? target, in FoundUser user) {
        Dictionary<string, string>? dict = ParseDict(target);
        if (dict == null) {
            return false;
        }

        foreach ((string key, string value) in dict) {
            int[] numbers = value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => int.TryParse(part, out int number) ? number : 0).ToArray();
            int first = numbers.Length > 0 ? numbers[0] : 0;
            IReadOnlyCollection<int> equips = user.EquipItemIds;
            bool passed = key switch {
                "jobId" => first == user.JobCode,
                "level" => numbers.Length == 2 && user.Level >= numbers[0] && user.Level <= numbers[1],
                "gender" => first == 2 || first == user.Gender,
                "equipItemIds" or "equipItemIdsAnd" => numbers.All(equips.Contains),
                "equipItemIdsOr" => numbers.Any(equips.Contains),
                "titleId" => first == user.TitleId,
                "rideeId" => first == user.RideId,
                "oppositeGender" => (first != 0 || value.Equals("true", StringComparison.OrdinalIgnoreCase)) == (user.FinderGender != user.Gender),
                _ => true,
            };
            if (!passed) {
                return false;
            }
        }
        return true;
    }

    // Quest sub-type 28 (QuestUserFindAction, actionkeyobject.cpp:3010 and CQuestManager::FindNearestQuestTarget,
    // questmanager_2.cpp:2010): the client offers the action only outside a PvP field, for another player
    // who is alive and within the InteractionDistance constant. A distance constant of 0 or less (not
    // loaded) tests nothing; slack is the server's room for position lag.
    public static bool CanFindUser(bool pvpField, bool self, bool targetDead, float distance, float reach, float slack) {
        if (pvpField || self || targetDead) {
            return false;
        }
        return reach <= 0 || distance <= reach + slack;
    }

    // The kind the dispatch box sends (CQuestManager::SendQuestMode20): 3 for a monologueAccept box, 4 for a
    // monologueComplete one (CStoryQuest m_7c, stringtable.cpp:197 and :241; the client's dispatch type numbers,
    // FUN_140751330, commonfiles/questdata.cpp:2758). directAccept and directComplete raise no box: the
    // server moves the player itself (DirectDispatch).
    public static bool IsDispatchKind(QuestDispatchType type, int kind) => type switch {
        QuestDispatchType.MonologueAccept => kind == 3,
        QuestDispatchType.MonologueComplete => kind == 4,
        _ => false,
    };

    // The dispatch a quest's start (when directAccept) or completion (when directComplete) moves the player to with no
    // box: the quest's own dispatch when it is of that type and names a map; else none.
    public static QuestDispatch? DirectDispatch(QuestDispatch? dispatch, QuestDispatchType when) =>
        when is QuestDispatchType.DirectAccept or QuestDispatchType.DirectComplete && dispatch is { MapId: not 0 } && dispatch.Type == when
            ? dispatch
            : null;

    // The portal a dispatch move arrives at: portal 0 names none (-1, the map's spawn point, FieldManager.SpawnPlayer).
    public static int DispatchPortal(int portalId) => portalId == 0 ? -1 : portalId;

    // The round Quest 26 may claim: CQuestManager::GetNextRound (questmanager_2.cpp:1572) sends the round after the
    // claimed one (CFieldMissionTable::GetNextRound, fieldmissiontable.cpp:160, the rounds in their mission count's
    // order; the first one after none), 0 after the last. A later round is not claimed past the one before it, and a
    // claimed round that is not a table round (data changed since) leaves none claimable, as in the client.
    public static int NextFieldMissionRound(IEnumerable<int> rounds, int progress) {
        List<int> sorted = rounds.Order().ToList();
        if (progress == 0 && sorted.Count > 0) {
            return sorted[0];
        }
        int index = sorted.IndexOf(progress);
        return index >= 0 && index + 1 < sorted.Count ? sorted[index + 1] : 0;
    }

    public static bool ClientStartsItself(QuestMetadata metadata, int mapId) {
        QuestMetadataBasic basic = metadata.Basic;
        return ClientStartsItself(basic.Type, basic.AutoStart, basic.Disabled, basic.ProgressMaps, mapId, basic.GuideType);
    }

    // The quest window's "go to" button (CQuestCommon::FUN_1407441f0, commonfiles/pvpinfo.cpp; the client sends Quest
    // mode 12 only when it holds): gotoNpc is enabled with a gotoField, the quest is started and every condition is
    // met (CQuest::IsComplete), and the character stands neither in the gotoField nor in a field of the quest's
    // complete npc (fieldmetadata.xml <npc>).
    public static bool CanGoToNpc(QuestMetadataGoToNpc goTo, QuestState state, bool conditionsMet, IReadOnlyList<int>? npcFields, int mapId) {
        if (!goTo.Enabled || goTo.MapId == 0 || state != QuestState.Started || !conditionsMet) {
            return false;
        }
        return mapId != goTo.MapId && npcFields?.Contains(mapId) != true;
    }

    // Quest 13 is sent only when CQuestCommon::FUN_1407443e0 (pvpinfo.cpp:262) is true: the row names a dungeon room
    // or an instance; a room is known and the current field is none of its fields; and the quest is in the row's
    // state kind: 1 = started with a condition open, 2 = started with every condition met (CQuest::IsComplete),
    // 3 = started. roomFields is null when the row's room is not in the room table.
    public static bool CanGoToDungeon(QuestMetadataGoToDungeon goTo, QuestState state, bool conditionsMet, IReadOnlyList<int>? roomFields, int mapId) {
        if (goTo.MapId == 0 && goTo.InstanceId == 0) {
            return false;
        }
        if (goTo.MapId != 0 && (roomFields == null || roomFields.Contains(mapId))) {
            return false;
        }
        if (state != QuestState.Started) {
            return false;
        }
        return (int) goTo.State switch {
            1 => !conditionsMet,
            2 => conditionsMet,
            3 => true,
            _ => false,
        };
    }

    // The map a row with an instance and no room moves to: the lowest map of that instance in instancefield.xml
    // (chosen here; the client names only the instance, and 1100002, 1100003 and 1100005 have several maps). 0 when
    // the instance has no map or the player is in one of its maps already.
    public static int GoToInstanceMap(int instanceId, IReadOnlyDictionary<int, InstanceFieldMetadata> fields, int mapId) {
        List<int> maps = fields.Where(entry => entry.Value.InstanceId == instanceId).Select(entry => entry.Key).Order().ToList();
        return instanceId == 0 || maps.Count == 0 || maps.Contains(mapId) ? 0 : maps[0];
    }

    // Quest 16, the "go" button of the Maple guide window (UILearningQuestDialog::vfunc_28 onOk,
    // uilearningquestdialog.cpp:163) sends the learning row it shows. The window shows a row on two paths:
    // - its own pick (LoadLearningQuest, :330; CQuestManager::FUN_1416d0260, questmanager_2.cpp:1610): the row's
    //   reqQuest has data; a reqQuest in progress or rewarded while its chapter is not all complete, else one the
    //   player may start. The reqField and reqLevel are checked only for a new row's popup, so the move skips them.
    // - its quest tree (BuildQuestTree, :470): a chapter not all complete (AreGroupQuestsComplete, :1249) that holds
    //   one of the player's quests or whose first quest the player may start (HasQuestInGroup, FUN_1416ce260); a
    //   chapter sends its first row, the lowest row id whose reqQuest is of that chapter.
    // No level is checked on either path. The server allows the union, never less.
    public static bool GuideOffered(bool reqQuestKnown, bool reqQuestHeld, bool reqQuestStartable, bool chapterComplete,
            bool firstRowOfChapter, bool holdsChapterQuest, bool firstChapterQuestStartable) =>
        reqQuestKnown && ((reqQuestHeld ? !chapterComplete : reqQuestStartable)
            || (firstRowOfChapter && !chapterComplete && (holdsChapterQuest || firstChapterQuestStartable)));
}
