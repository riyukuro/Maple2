using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.Util;

// Client sender: client/ms2/questmanager_2.cpp:2206 (count, then one quest id each); the ids come from the
// quest table's self-starting list and the list of the current field (commonfiles/questdata.cpp:1951).
public class QuestRulesTests {
    [Test]
    public void ClientBytes_OnlySelfStartingIdsPass() {
        var writer = new ByteWriter();
        writer.WriteInt(3);
        writer.WriteInt(1);
        writer.WriteInt(2);
        writer.WriteInt(3);
        var reader = new ByteReader(writer.Buffer.AsSpan(0, writer.Length).ToArray(), 0);

        // 1: self-starting world quest, 2: exploration quest of field 2000001, 3: a quest given by an NPC.
        (QuestType Type, bool Auto, bool Locked, int[]? Maps)[] table = [
            (QuestType.WorldQuest, true, false, null),
            (QuestType.FieldMission, false, false, [2000001, 2000002]),
            (QuestType.EpicQuest, false, false, null),
        ];
        int count = reader.ReadInt();
        var passed = new System.Collections.Generic.List<int>();
        for (int i = 0; i < count; i++) {
            int id = reader.ReadInt();
            (QuestType type, bool auto, bool locked, int[]? maps) = table[id - 1];
            if (QuestRules.ClientStartsItself(type, auto, locked, maps, 2000001)) {
                passed.Add(id);
            }
        }

        Assert.That(reader.Position, Is.EqualTo(16));
        Assert.That(passed, Is.EqualTo(new[] { 1, 2 }));
    }

    [TestCase(QuestType.EpicQuest, true, true, false)] // locked
    [TestCase(QuestType.EpicQuest, false, false, false)] // given by an NPC
    [TestCase(QuestType.EpicQuest, true, false, true)]
    [TestCase(QuestType.FieldMission, true, false, false)] // exploration quests go by field only
    public void ClientStartsItself_OtherTypes(QuestType type, bool autoStart, bool locked, bool expected) {
        Assert.That(QuestRules.ClientStartsItself(type, autoStart, locked, null, 2000001), Is.EqualTo(expected));
    }

    // CQuestManagerCommon::FUN_140746e60 (questdata.cpp:673), KR rows, all autoStart: 70000001 (daily mission,
    // guideType 1 level) is listed; 70100000 (daily mission, guideType 2 level_boost), 91000016 (field quest) and
    // a wedding mission are not.
    [TestCase(QuestType.DailyMission, 1, true)]
    [TestCase(QuestType.DailyMission, 2, false)]
    [TestCase(QuestType.DailyMission, 0, false)]
    [TestCase(QuestType.FieldQuest, 0, false)]
    [TestCase(QuestType.WeddingMission, 0, false)]
    [TestCase(QuestType.EventMission, 0, true)]
    public void ClientStartsItself_TypesTheClientDrops(QuestType type, int guideType, bool expected) {
        Assert.That(QuestRules.ClientStartsItself(type, true, false, null, 2000001, guideType), Is.EqualTo(expected));
    }

    // Quest sub-type 19: the gate of CQuestCommon::FUN_140744670 (questdata.cpp:221) and the alive check.
    [TestCase(QuestState.Started, true, 2000002, 2000001, false, true)]
    [TestCase(QuestState.Completed, true, 2000002, 2000001, false, false)] // not in progress
    [TestCase(QuestState.Started, false, 2000002, 2000001, false, false)] // no useReEntryHiddenMap
    [TestCase(QuestState.Started, true, 0, 2000001, false, false)] // first progress map not set
    [TestCase(QuestState.Started, true, 2000001, 2000001, false, false)] // already there
    [TestCase(QuestState.Started, true, 2000002, 2000001, true, false)] // dead
    public void CanReEnterHiddenMap(QuestState state, bool flag, int firstMap, int mapId, bool isDead, bool expected) {
        Assert.That(QuestRules.CanReEnterHiddenMap(state, flag, [firstMap, 2000009], mapId, isDead), Is.EqualTo(expected));
    }

    [TestCase(true, false, true)]
    [TestCase(false, false, false)]
    [TestCase(true, true, false)]
    [TestCase(false, true, false)]
    public void HiddenMapEnterable(bool inMetadata, bool notInPlayedClient, bool expected) {
        Assert.That(QuestRules.HiddenMapEnterable(inMetadata, notInPlayedClient), Is.EqualTo(expected));
    }

    [Test]
    public void CanReEnterHiddenMap_NoProgressMaps() {
        Assert.That(QuestRules.CanReEnterHiddenMap(QuestState.Started, true, null, 2000001, false), Is.False);
        Assert.That(QuestRules.CanReEnterHiddenMap(QuestState.Started, true, [], 2000001, false), Is.False);
    }

    // Quest sub-type 28: the tests of CQuestConditionCheckerUserFind (conditionutil.cpp:882). Made-up ids.
    private static readonly QuestRules.FoundUser Found = new(JobCode: 30, Level: 42, Gender: 1, FinderGender: 0, TitleId: 777, RideId: 555, EquipItemIds: [1001, 1002]);

    [TestCase("dict:{jobId:30}", true)]
    [TestCase("dict:{jobId:40}", false)]
    [TestCase("dict:{level:40 100}", true)]
    [TestCase("dict:{level:43 100}", false)]
    [TestCase("dict:{level:40}", false)] // the client refuses a level that is not a pair
    [TestCase("dict:{gender:1}", true)]
    [TestCase("dict:{gender:0}", false)]
    [TestCase("dict:{gender:2}", true)] // 2 is either
    [TestCase("dict:{equipItemIds:1001 1002}", true)]
    [TestCase("dict:{equipItemIds:1001 1003}", false)]
    [TestCase("dict:{equipItemIdsAnd:1001 1003}", false)]
    [TestCase("dict:{equipItemIdsOr:1003 1002}", true)]
    [TestCase("dict:{equipItemIdsOr:1003 1004}", false)]
    [TestCase("dict:{titleId:777}", true)]
    [TestCase("dict:{titleId:778}", false)]
    [TestCase("dict:{rideeId:555}", true)]
    [TestCase("dict:{rideeId:556}", false)]
    [TestCase("dict:{oppositeGender:1}", true)]
    [TestCase("dict:{oppositeGender:0}", false)]
    [TestCase("dict:{somethingElse:5}", true)] // a key without a test is skipped
    [TestCase("titleId:777", false)] // not a dictionary
    public void MatchesUserFind_OneKey(string target, bool expected) {
        Assert.That(QuestRules.MatchesUserFind([target], Found), Is.EqualTo(expected));
    }

    [Test]
    public void MatchesUserFind_SplitDictionaryNeedsEveryKey() {
        // The ingest splits the target on commas, so a dictionary of three keys arrives as three pieces.
        Assert.That(QuestRules.MatchesUserFind(["dict:{level:30 100", "gender:1", "jobId:30}"], Found), Is.True);
        Assert.That(QuestRules.MatchesUserFind(["dict:{level:30 100", "gender:0", "jobId:30}"], Found), Is.False);
        Assert.That(QuestRules.MatchesUserFind(null, Found), Is.False);
        Assert.That(QuestRules.MatchesUserFind([], Found), Is.False);
        Assert.That(QuestRules.ParseDict(["dict:{level:30 100", "gender:1}"]), Is.EqualTo(new System.Collections.Generic.Dictionary<string, string> { ["level"] = "30 100", ["gender"] = "1" }));
    }

    [TestCase(false, false, false, 200f, 155f, 150f, true)]
    [TestCase(false, false, false, 306f, 155f, 150f, false)] // too far
    [TestCase(false, false, false, 9000f, 0f, 150f, true)] // constant not loaded
    [TestCase(true, false, false, 10f, 155f, 150f, false)] // PvP field
    [TestCase(false, true, false, 0f, 155f, 150f, false)] // the player's own id
    [TestCase(false, false, true, 10f, 155f, 150f, false)] // dead target
    public void CanFindUser(bool pvpField, bool self, bool targetDead, float distance, float reach, float slack, bool expected) {
        Assert.That(QuestRules.CanFindUser(pvpField, self, targetDead, distance, reach, slack), Is.EqualTo(expected));
    }

    [Test]
    public void ClientStartsItself_ExplorationQuestOfAnotherField() {
        Assert.That(QuestRules.ClientStartsItself(QuestType.FieldMission, false, false, [2000002, 2000001], 2000001), Is.False);
        Assert.That(QuestRules.ClientStartsItself(QuestType.FieldMission, false, false, [], 2000001), Is.False);
    }

    // Client rule: CQuestManagerCommon::vfunc_o10_21 (commonfiles/questdata.cpp:376) and NextWeekdayStart
    // (timeutil.cpp:403). 2026-11-11 is a Wednesday (weekday 4).
    private static long Local(int year, int month, int day, int hour) =>
        new DateTimeOffset(new DateTime(year, month, day, hour, 0, 0, DateTimeKind.Local)).ToUnixTimeSeconds();

    [TestCase(0, 0, 2026, 11, 20, false)] // done once
    [TestCase(2, 0, 2026, 11, 11, false)] // daily, same day
    [TestCase(2, 0, 2026, 11, 12, true)] // daily, next day
    [TestCase(3, 2, 2026, 11, 15, false)] // weekly reset monday: sunday before it
    [TestCase(3, 2, 2026, 11, 16, true)] // weekly reset monday: from monday
    [TestCase(3, 4, 2026, 11, 17, false)] // weekly reset wednesday, started on a wednesday: a week later
    [TestCase(3, 4, 2026, 11, 18, true)]
    [TestCase(1, 0, 2026, 11, 11, true)] // other repeat: at once
    public void CanStartAgain_ClientRule(int repeat, int resetWeekday, int year, int month, int day, bool expected) {
        long started = Local(2026, 11, 11, 23);
        var now = new DateTime(year, month, day, 0, 30, 0, DateTimeKind.Local);
        Assert.That(QuestRules.CanStartAgain(repeat, resetWeekday, started, now), Is.EqualTo(expected));
    }

    [TestCase("", 0)]
    [TestCase("sun", 1)]
    [TestCase("Mon", 2)]
    [TestCase("SAT", 7)]
    [TestCase("60", 0)] // a duration, not a day
    public void ResetWeekday_ClientNames(string usePeriod, int expected) {
        Assert.That(Maple2.Model.Metadata.QuestPeriod.ResetWeekday(usePeriod), Is.EqualTo(expected));
    }

    // Made-up fields: go-to field 100, complete npc in 200 and 201.
    [TestCase(true, 100, QuestState.Started, true, 300, true)]
    [TestCase(false, 100, QuestState.Started, true, 300, false)] // gotoNpc not enabled
    [TestCase(true, 0, QuestState.Started, true, 300, false)] // no gotoField
    [TestCase(true, 100, QuestState.Completed, true, 300, false)] // already rewarded
    [TestCase(true, 100, QuestState.Started, false, 300, false)] // a condition not met yet
    [TestCase(true, 100, QuestState.Started, true, 100, false)] // already in the gotoField
    [TestCase(true, 100, QuestState.Started, true, 201, false)] // in a field of the complete npc
    public void GoToNpc_ClientButtonRule(bool enabled, int gotoField, QuestState state, bool met, int mapId, bool expected) {
        var goTo = new Maple2.Model.Metadata.QuestMetadataGoToNpc(enabled, gotoField, 1);
        Assert.That(QuestRules.CanGoToNpc(goTo, state, met, [200, 201], mapId), Is.EqualTo(expected));
    }

    // Quest 13's client rule (CQuestCommon::FUN_1407443e0). Made-up room 500 with the fields 600 and 601, instance 700.
    [TestCase(1, 500, 0, QuestState.Started, false, 300, true)] // kind 1: a condition open
    [TestCase(1, 500, 0, QuestState.Started, true, 300, false)]
    [TestCase(2, 500, 0, QuestState.Started, true, 300, true)] // kind 2: every condition met
    [TestCase(2, 500, 0, QuestState.Started, false, 300, false)]
    [TestCase(3, 500, 0, QuestState.Started, true, 300, true)] // kind 3: started
    [TestCase(3, 500, 0, QuestState.Started, false, 300, true)]
    [TestCase(3, 500, 0, QuestState.Completed, true, 300, false)] // already rewarded
    [TestCase(0, 500, 0, QuestState.Started, false, 300, false)] // no kind
    [TestCase(3, 500, 0, QuestState.Started, true, 601, false)] // in a field of the room
    [TestCase(3, 501, 0, QuestState.Started, true, 300, false)] // a room not in the table
    [TestCase(3, 0, 0, QuestState.Started, true, 300, false)] // neither a room nor an instance
    [TestCase(1, 0, 700, QuestState.Started, false, 300, true)] // an instance, no room
    [TestCase(1, 0, 700, QuestState.Started, true, 300, false)]
    public void GoToDungeon_ClientButtonRule(int kind, int room, int instance, QuestState state, bool met, int mapId, bool expected) {
        var goTo = new Maple2.Model.Metadata.QuestMetadataGoToDungeon((QuestState) kind, room, instance);
        IReadOnlyList<int>? roomFields = room == 500 ? [600, 601] : null;
        Assert.That(QuestRules.CanGoToDungeon(goTo, state, met, roomFields, mapId), Is.EqualTo(expected));
    }

    // KR instancefield.xml: instance 1100003 has the maps 2000388, 2000389 and 2000390; the lowest is taken, none
    // when the player is in one of them or the instance has no map.
    [Test]
    public void GoToInstanceMap_LowestMapOfTheInstance() {
        Dictionary<int, Maple2.Model.Metadata.InstanceFieldMetadata> fields = new[] { 2000390, 2000388, 2000389 }.ToDictionary(id => id,
            id => new Maple2.Model.Metadata.InstanceFieldMetadata(id, InstanceType.none, 1100003, false, 0, true, 0, 0, 0, 0));
        Assert.Multiple(() => {
            Assert.That(QuestRules.GoToInstanceMap(1100003, fields, 2000402), Is.EqualTo(2000388));
            Assert.That(QuestRules.GoToInstanceMap(1100003, fields, 2000389), Is.EqualTo(0));
            Assert.That(QuestRules.GoToInstanceMap(1100004, fields, 2000402), Is.EqualTo(0));
            Assert.That(QuestRules.GoToInstanceMap(0, fields, 2000402), Is.EqualTo(0));
        });
    }

    // The talk a quest's script opens with at an npc: the accept talk for a quest not held or one that can be
    // started again, the progress talk for a started quest (also at its complete npc while a condition is open),
    // the complete talk only with every condition met at the complete npc, none for a completed quest.
    [TestCase(null, false, false, false, 100)]
    [TestCase(QuestState.None, false, false, true, 100)]
    [TestCase(QuestState.Started, false, false, false, 200)]
    [TestCase(QuestState.Started, false, false, true, 200)]
    [TestCase(QuestState.Started, false, true, false, 200)]
    [TestCase(QuestState.Started, false, true, true, 300)]
    [TestCase(QuestState.Completed, false, true, true, 0)]
    [TestCase(QuestState.Completed, true, true, true, 100)]
    public void TalkStateBase(QuestState? held, bool canStartAgain, bool conditionsMet, bool atCompleteNpc, int expected) {
        Assert.That(QuestRules.TalkStateBase(held, canStartAgain, conditionsMet, atCompleteNpc), Is.EqualTo(expected));
    }

    // The complete request's npc: the quest's complete npc on the field (npc id 0: not on the field), or none for a
    // quest that is completed remotely or has no complete npc.
    // A remote completion that names a field: on that field only; at the npc from any.
    [TestCase(11000001, QuestRemoteType.None, true, 11000001, true)]
    [TestCase(11000001, QuestRemoteType.None, true, 11000002, false)]
    [TestCase(11000001, QuestRemoteType.None, true, 0, false)]
    [TestCase(11000001, QuestRemoteType.Popup, true, 11000001, true)]
    [TestCase(0, QuestRemoteType.None, true, 11000002, false)]
    [TestCase(0, QuestRemoteType.Cinematic, true, 11000002, false, 2000001)]
    [TestCase(11000001, QuestRemoteType.None, false, 0, false)]
    [TestCase(11000001, QuestRemoteType.Popup, false, 0, true)]
    [TestCase(0, QuestRemoteType.None, false, 0, true)]
    [TestCase(11000001, QuestRemoteType.Popup, false, 0, true, 2000023)]
    [TestCase(11000001, QuestRemoteType.Popup, false, 0, false, 2000001)]
    [TestCase(11000001, QuestRemoteType.Popup, true, 11000001, true, 2000001)]
    [TestCase(0, QuestRemoteType.None, false, 0, true, 2000001)]
    public void CanCompleteAt(int completeNpc, QuestRemoteType remote, bool named, int npcId, bool expected, int remoteMap = 0) {
        Maple2.Model.Metadata.QuestMetadata data = Maple2.Server.Tests.Game.TestGameSession.QuestData(90000001);
        data = data with {
            Basic = data.Basic with { CompleteNpc = completeNpc },
            RemoteComplete = new Maple2.Model.Metadata.QuestRemoteComplete(remote, remoteMap, false),
        };
        Assert.That(QuestRules.CanCompleteAt(data, named, npcId, 2000023, false), Is.EqualTo(expected));
    }

    // Without an npc, a quest without a complete npc or a remote completion is completed by Quest 4 only when it is
    // no type the client claims on its own page (Quest 0x18, 0x1b, 0x1d, 0x27, the alliance window, the field mission
    // count): the popup talk sends Quest 4 without an npc only for a field quest or a remote completion
    // (uipopupnpctalkdialog.cpp:127-135, 156-175).
    [TestCase(QuestType.EpicQuest, true)]
    [TestCase(QuestType.FieldQuest, true)]
    [TestCase(QuestType.WorldQuest, true)]
    [TestCase(QuestType.DailyMission, false)]
    [TestCase(QuestType.FieldMission, false)]
    [TestCase(QuestType.EventMission, false)]
    [TestCase(QuestType.MentoringMission, false)]
    [TestCase(QuestType.AllianceQuest, false)]
    [TestCase(QuestType.WeddingMission, false)]
    public void CanCompleteAt_WithoutAnNpc_NotTheClaimPageTypes(QuestType type, bool expected) {
        Maple2.Model.Metadata.QuestMetadata data = Maple2.Server.Tests.Game.TestGameSession.QuestData(90000001, type);
        Assert.That(QuestRules.CanCompleteAt(data, false, 0, 2000023, false), Is.EqualTo(expected));
    }

    // remoteComplete requireDungeonClear (10003060/61/65): the remote complete is taken only after a dungeon or mini
    // game result was shown on this field (CStoryQuest::FUN_14180fc80 through CQuestManager::FUN_1416d0760,
    // stringtable.cpp:342-345); the talk with the complete npc does not need it.
    [TestCase(false, false, 2000023, false)]
    [TestCase(false, true, 2000023, true)]
    [TestCase(false, true, 2000001, false)]
    [TestCase(true, false, 2000023, true)]
    public void CanCompleteAt_RequireDungeonClear(bool named, bool dungeonResult, int remoteMap, bool expected) {
        Maple2.Model.Metadata.QuestMetadata data = Maple2.Server.Tests.Game.TestGameSession.QuestData(10003060);
        data = data with {
            Basic = data.Basic with { CompleteNpc = 11000001 },
            RemoteComplete = new Maple2.Model.Metadata.QuestRemoteComplete(QuestRemoteType.Cinematic, remoteMap, true),
        };
        Assert.That(QuestRules.CanCompleteAt(data, named, named ? 11000001 : 0, 2000023, dungeonResult), Is.EqualTo(expected));
    }

    // CQuestCommon::GetEndTime / IsExpired (commonfiles/questdata.cpp:241, 253): a duration ends minutes after the
    // start, a reset weekday at the start of that weekday after the start, an event tag at its term's end (0 when the
    // term is gone or the quest was started outside it), and both at the earlier one. A quest with none never ends.
    private static Maple2.Model.Metadata.QuestMetadataBasic Basic(int weekday = 0, int minutes = 0, string tag = "") =>
        TestGameSession.QuestData(90000001).Basic with { ResetWeekday = weekday, DurationMinutes = minutes, EventTag = tag };

    private const long Start = 1_800_000_000;

    [TestCase(0, false)]
    [TestCase(30 * 60 - 1, false)]
    [TestCase(30 * 60, true)]
    public void Duration_EndsMinutesAfterTheStart(long elapsed, bool expired) {
        Assert.That(QuestRules.EndTime(Basic(minutes: 30), Start, Start + elapsed, null), Is.EqualTo(Start + 30 * 60));
        Assert.That(QuestRules.IsExpired(Basic(minutes: 30), Start, Start + elapsed, null), Is.EqualTo(expired));
    }

    [Test]
    public void Weekday_EndsAtTheNextStartOfThatWeekday() {
        // A Monday (weekday 2) start ends at the next Monday's midnight, local time.
        var monday = new DateTime(2026, 11, 9, 10, 0, 0, DateTimeKind.Local);
        long start = new DateTimeOffset(monday).ToUnixTimeSeconds();
        long end = new DateTimeOffset(new DateTime(2026, 11, 16, 0, 0, 0, DateTimeKind.Local)).ToUnixTimeSeconds();
        Assert.That(QuestRules.EndTime(Basic(weekday: 2), start, start, null), Is.EqualTo(end));
        Assert.That(QuestRules.IsExpired(Basic(weekday: 2), start, end - 1, null), Is.False);
        Assert.That(QuestRules.IsExpired(Basic(weekday: 2), start, end, null), Is.True);
    }

    [Test]
    public void EventTag_EndsWithItsTerm() {
        (long, long) term = (Start - 100, Start + 1000);
        Assert.That(QuestRules.EndTime(Basic(tag: "t"), Start, Start, term), Is.EqualTo(Start + 1000));
        Assert.That(QuestRules.EndTime(Basic(tag: "t"), Start, Start, null), Is.EqualTo(0));
        Assert.That(QuestRules.EndTime(Basic(tag: "t"), Start - 200, Start, term), Is.EqualTo(0));
        Assert.That(QuestRules.EndTime(Basic(minutes: 10, tag: "t"), Start, Start, term), Is.EqualTo(Start + 600));
        Assert.That(QuestRules.IsExpired(Basic(tag: "t"), Start, Start, term), Is.False);
        Assert.That(QuestRules.IsExpired(Basic(tag: "t"), Start, Start, null), Is.True);
    }

    [Test]
    public void NoEndFields_NeverExpires() {
        Assert.That(QuestRules.IsExpired(Basic(), Start, long.MaxValue, null), Is.False);
    }

    // The accept reward grant covers a start at its own completion count; for an event quest only within the run of
    // the term it was given in (the client offers the quest again in another run).
    [Test]
    public void AcceptRewardGiven_SameCountAndSameRunOnly() {
        var term = new Maple2.Model.Metadata.TermTagTable.Entry(1, "Term", 1000, 2000);
        var day = new DateTime(2024, 5, 15, 12, 0, 0, DateTimeKind.Local); // a Wednesday
        long time = new DateTimeOffset(day).ToUnixTimeSeconds();
        bool Given((int, long)? grant, int count, Maple2.Model.Metadata.TermTagTable.Entry? running, int repeat = 0, int days = 0) =>
            QuestRules.AcceptRewardGiven(grant, count, running, repeat, 6, day.AddDays(days));
        Assert.Multiple(() => {
            Assert.That(Given(null, 0, null), Is.False);
            Assert.That(Given((0, 1500), 0, null), Is.True);
            Assert.That(Given((0, 1500), 1, null), Is.False);
            Assert.That(Given((3, 1500), 0, null), Is.False);
            Assert.That(Given((0, 1500), 0, term), Is.True);
            Assert.That(Given((0, 500), 0, term), Is.False);
            Assert.That(Given((0, 2000), 0, term), Is.False);
            // A daily quest: the same calendar day; a weekly one: until the reset weekday; any other: no period.
            Assert.That(Given((0, time), 0, null, repeat: 2), Is.True);
            Assert.That(Given((0, time), 0, null, repeat: 2, days: 1), Is.False);
            Assert.That(Given((0, time), 0, null, repeat: 3, days: 1), Is.True);
            Assert.That(Given((0, time), 0, null, repeat: 3, days: 7), Is.False);
            Assert.That(Given((0, time), 0, null, repeat: 1, days: 30), Is.True);
        });
    }
}
