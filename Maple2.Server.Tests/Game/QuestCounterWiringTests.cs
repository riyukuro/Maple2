using System.Collections.Generic;
using Maple2.Database.Storage;
using Maple2.File.Ingest;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// The quest counters of condition types that had no writer, with the KR and NA quest rows' conditions as the ingest
// reads them (QuestMapper: ConvertCodes of the code and the target). Each test fails when its report is taken out.
public class QuestCounterWiringTests : TriggerTestBase {
    private const int QuestId = 91000001;

    private static ConditionMetadata Condition(ConditionType type, long value, string[] code, string[] target) =>
        new(type, value == 0 ? 1 : value, code.ConvertCodes(), target.ConvertCodes());

    private Quest StartQuest(params ConditionMetadata[] conditions) =>
        test.StartQuest(TestGameSession.QuestData(QuestId) with { Conditions = conditions });

    #region repeat_quest_clear (QuestManager.Complete)
    private void StartCompletion() {
        Start();
        test.SetTable(new ChangeJobTable(new Dictionary<Job, ChangeJobMetadata>()));
        test.SetTable(new ChapterBookTable(new Dictionary<int, ChapterBookTable.Entry>()));
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType>()));
    }

    private Quest Completed(int id, QuestMetadataBasic basic) =>
        test.StartQuest(TestGameSession.QuestData(id) with { Basic = basic });

    // 89080063 (NA): <condition type="repeat_quest_clear" code="73000001-73000040" value="3" />: each completed
    // repeatable quest of the code counts (the guild daily quests are repeat 2); a quest completed once, or a
    // repeatable quest outside the code, does not.
    [Test]
    public void RepeatQuestClear_89080063_EachRepeatableQuestOfTheCode() {
        StartCompletion();
        Quest quest = StartQuest(Condition(ConditionType.repeat_quest_clear, 3, ["73000001-73000040"], []));
        QuestMetadataBasic basic = TestGameSession.QuestData(0).Basic;

        Assert.That(test.Session.Quest.Complete(Completed(73000001, basic)), Is.True);
        Assert.That(test.Session.Quest.Complete(Completed(73000041, basic with { Repeat = 2 })), Is.True);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(0));
        Assert.That(test.Session.Quest.Complete(Completed(73000002, basic with { Repeat = 2 })), Is.True);
        Assert.That(test.Session.Quest.Complete(Completed(73000003, basic with { Repeat = 2 })), Is.True);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(2));
    }

    // 89080070 (NA): code 73000050-73000059, the guild weekly quests (repeat 3).
    [Test]
    public void RepeatQuestClear_89080070_AWeeklyQuestOfTheCode() {
        StartCompletion();
        Quest quest = StartQuest(Condition(ConditionType.repeat_quest_clear, 1, ["73000050-73000059"], []));
        QuestMetadataBasic basic = TestGameSession.QuestData(0).Basic;

        Assert.That(test.Session.Quest.Complete(Completed(73000050, basic with { Repeat = 3 })), Is.True);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(1));
    }
    #endregion
}
