using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Model;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Database;

// A stored quest is loaded with the conditions its data has now: data that gained or lost one since the quest was
// stored must not keep the character from loading.
public class QuestConditionLoadTests {
    [TestCase(1, new[] { 11 })]
    [TestCase(2, new[] { 11, 12 })]
    [TestCase(3, new[] { 11, 12, 0 })]
    [TestCase(0, new int[0])]
    public void Load_TakesTheDatasConditions(int conditions, int[] counters) {
        var stored = new Quest {
            Id = 10001,
            State = QuestState.Started,
            Conditions = new SortedDictionary<int, QuestCondition> { [0] = new() { Counter = 11 }, [1] = new() { Counter = 12 } },
        };
        QuestMetadata metadata = TestGameSession.QuestData(10001) with {
            Conditions = Enumerable.Range(0, conditions).Select(i => new ConditionMetadata(ConditionType.unknown, 100 + i, null, null)).ToArray(),
        };

        Maple2.Model.Game.Quest quest = stored.Convert(metadata);

        Assert.That(quest.Conditions.Values.Select(condition => condition.Counter), Is.EqualTo(counters));
        Assert.That(quest.Conditions.Select(entry => entry.Value.Metadata.Value), Is.EqualTo(metadata.Conditions.Select(condition => condition.Value)));
    }
}
