using System.Linq;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// An npc row with fewer `prob` weights than `action` names keeps every action (NpcMapper.Actions).
public class NpcActionsTests {
    [Test]
    public void ActionWithoutWeightIsKeptAtZero() {
        NpcAction[] actions = NpcMapper.Actions(["Idle_A", "Bore_A", "Walk_A"], [4500]);

        Assert.That(actions.Select(action => action.Name), Is.EqualTo(new[] { "Idle_A", "Bore_A", "Walk_A" }));
        Assert.That(actions.Select(action => action.Probability), Is.EqualTo(new[] { 4500, 0, 0 }));
    }

    [Test]
    public void ListedWeightsAreKept() {
        NpcAction[] actions = NpcMapper.Actions(["Idle_A", "Bore_A"], [4500, 1500]);

        Assert.That(actions.Select(action => action.Probability), Is.EqualTo(new[] { 4500, 1500 }));
    }

    [Test]
    public void WeightWithoutActionIsDropped() {
        Assert.That(NpcMapper.Actions(["Idle_A"], [4500, 1500]).Select(action => action.Name), Is.EqualTo(new[] { "Idle_A" }));
    }
}
