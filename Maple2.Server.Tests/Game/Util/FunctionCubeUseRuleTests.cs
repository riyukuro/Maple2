using Maple2.Model.Enum;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.Util;

public class FunctionCubeUseRuleTests {
    // The client opens a FunctionUI cube's dialog only in state 2 or its move 5 (functioncubeobject.cpp:464-467).
    [Test]
    public void AFunctionUiCubeIsTakenToTheSecondState() {
        Assert.That(FunctionCubeUseRule.TakenState(InteractCubeControlType.FunctionUI, InteractCubeState.InUse), Is.EqualTo(InteractCubeState.Available));
        Assert.That(FunctionCubeUseRule.IsTaken(InteractCubeControlType.FunctionUI, InteractCubeState.Available, InteractCubeState.InUse), Is.True);
        Assert.That(FunctionCubeUseRule.IsTaken(InteractCubeControlType.FunctionUI, InteractCubeState.InUse, InteractCubeState.InUse), Is.False);
    }

    // Cubes that start at 0 (a seat, a door, a lamp) are taken to 1.
    [TestCase(InteractCubeControlType.None)]
    [TestCase(InteractCubeControlType.Switch)]
    [TestCase(InteractCubeControlType.Skill)]
    [TestCase(InteractCubeControlType.Ride)]
    [TestCase(InteractCubeControlType.SpawnNPC)]
    [TestCase(InteractCubeControlType.InstallNPC)]
    public void ACubeThatStartsAtZeroIsTakenToOne(InteractCubeControlType type) {
        Assert.That(FunctionCubeUseRule.TakenState(type, InteractCubeState.None), Is.EqualTo(InteractCubeState.InUse));
        Assert.That(FunctionCubeUseRule.IsTaken(type, InteractCubeState.InUse, InteractCubeState.None), Is.True);
    }

    // Every ride of the data (50600001-07), OpenWeb 90000001 and the SpawnNPC cubes start at 1: taken to 1 a use would
    // find them already taken. They go to 2.
    [TestCase(InteractCubeControlType.Ride)]
    [TestCase(InteractCubeControlType.OpenWeb)]
    [TestCase(InteractCubeControlType.SpawnNPC)]
    public void ACubeThatStartsAtOneIsTakenToTwo(InteractCubeControlType type) {
        Assert.That(FunctionCubeUseRule.TakenState(type, InteractCubeState.InUse), Is.EqualTo(InteractCubeState.Available));
        Assert.That(FunctionCubeUseRule.IsTaken(type, InteractCubeState.Available, InteractCubeState.InUse), Is.True);
        Assert.That(FunctionCubeUseRule.IsTaken(type, InteractCubeState.InUse, InteractCubeState.InUse), Is.False);
    }

    // A switch toggles between its two states: the inhibitors (50400078/79/80/93/94/95/126) start at 1 and go 1, 0, 1.
    [Test]
    public void ASwitchThatStartsAtOneIsTakenToZero() {
        Assert.That(FunctionCubeUseRule.TakenState(InteractCubeControlType.Switch, InteractCubeState.InUse), Is.EqualTo(InteractCubeState.None));
        Assert.That(FunctionCubeUseRule.IsTaken(InteractCubeControlType.Switch, InteractCubeState.None, InteractCubeState.InUse), Is.True);
    }
}
