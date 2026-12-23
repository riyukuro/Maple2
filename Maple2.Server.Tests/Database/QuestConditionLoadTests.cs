using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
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

    // A condition is named by a letter here: a small letter is another needed count of the same condition, a digit is a
    // condition of another type.
    private static ConditionMetadata Named(char name) => char.IsDigit(name)
        ? new ConditionMetadata(ConditionType.map, 5, new ConditionMetadata.Parameters(Integers: [name]), null)
        : new ConditionMetadata(ConditionType.npc, char.IsLower(name) ? 90 : 100, new ConditionMetadata.Parameters(Integers: [char.ToUpper(name), 7]), null);

    private static QuestMetadata Data(string names) => TestGameSession.QuestData(10001) with { Conditions = names.Select(Named).ToArray() };

    // The first condition of the held quest has the counter 11, the next 12 and so on; stored as the save stores it.
    private static Quest Stored(string names, QuestState state = QuestState.Started) {
        QuestMetadata metadata = Data(names);
        var held = new Maple2.Model.Game.Quest(metadata) { State = state };
        for (int i = 0; i < names.Length; i++) {
            held.Conditions.Add(i, new Maple2.Model.Game.Quest.Condition(metadata.Conditions[i]) { Counter = 11 + i });
        }
        Quest stored = held;
        stored.Conditions = JsonSerializer.Deserialize<SortedDictionary<int, QuestCondition>>(JsonSerializer.Serialize(stored.Conditions))!;
        return stored;
    }

    [TestCase("ABC", "ABC", new[] { 11, 12, 13 }, TestName = "HeldQuest_SameData")]
    [TestCase("ABC", "AC", new[] { 11, 13 }, TestName = "HeldQuest_OneRemovedFromTheMiddle")]
    [TestCase("ABC", "BC", new[] { 12, 13 }, TestName = "HeldQuest_TheFirstRemoved")]
    [TestCase("ABC", "AXBC", new[] { 11, 0, 12, 13 }, TestName = "HeldQuest_OneAddedInTheMiddle")]
    [TestCase("ABC", "CAB", new[] { 13, 11, 12 }, TestName = "HeldQuest_AnotherOrder")]
    [TestCase("ABC", "AbC", new[] { 11, 12, 13 }, TestName = "HeldQuest_AnotherNeededCount")]
    [TestCase("AAB", "AAB", new[] { 11, 12, 13 }, TestName = "HeldQuest_TheSameConditionTwice")]
    [TestCase("ABC", "AXC", new[] { 11, 12, 13 }, TestName = "HeldQuest_OtherCodesAtThePlace")]
    [TestCase("ABC", "A1C", new[] { 11, 0, 13 }, TestName = "HeldQuest_AnotherTypeAtThePlace")]
    public void HeldQuest_EachConditionKeepsItsOwnCounter(string before, string now, int[] counters) {
        Maple2.Model.Game.Quest quest = Stored(before).Convert(Data(now));

        Assert.That(quest.Conditions.Values.Select(condition => condition.Counter), Is.EqualTo(counters));
        Assert.That(quest.Conditions.Keys, Is.EqualTo(Enumerable.Range(0, now.Length)));
    }

    // A completed quest's conditions count no more, so its row keeps the short form.
    [Test]
    public void CompletedQuest_StoresTheCountersOnly() {
        Quest stored = Stored("AB", QuestState.Completed);
        Assert.That(stored.Convert(Data("AB")).Conditions.Values.Select(condition => condition.Counter), Is.EqualTo(new[] { 11, 12 }));
        Assert.That(JsonSerializer.Serialize(stored.Conditions, Maple2.Database.Extensions.PropertyBuilderExtensions.Options),
            Is.EqualTo("{\"0\":{\"Counter\":11},\"1\":{\"Counter\":12}}"));
    }
}
