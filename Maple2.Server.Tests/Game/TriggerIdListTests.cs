using Maple2.Server.Game.Trigger.Helpers;

namespace Maple2.Server.Tests.Game;

// The id lists the trigger scripts write: "," and "." separate ids, ranges and "all" stand for several, and an empty
// part is skipped.
public class TriggerIdListTests {
    [TestCase("8300.8301.8302", new[] { 8300, 8301, 8302 })]
    [TestCase("1,2,3", new[] { 1, 2, 3 })]
    [TestCase("1.2,3", new[] { 1, 2, 3 })]
    [TestCase("90101,90103,90105,", new[] { 90101, 90103, 90105 })]
    [TestCase("101,102,,506", new[] { 101, 102, 506 })]
    [TestCase(" 7 , 8 ", new[] { 7, 8 })]
    [TestCase("5000-5002", new[] { 5000, 5001, 5002 })]
    [TestCase("5002-5000", new[] { 5000, 5001, 5002 })]
    [TestCase("1,5-7,9", new[] { 1, 5, 6, 7, 9 })]
    [TestCase("1.5-7.9", new[] { 1, 5, 6, 7, 9 })]
    [TestCase("-1", new[] { -1 })]
    [TestCase("-1,4", new[] { -1, 4 })]
    [TestCase("12", new[] { 12 })]
    [TestCase("All", new[] { -1 })]
    [TestCase("", new int[0])]
    [TestCase(null, new int[0])]
    public void IdList(string? value, int[] expected) {
        Assert.That(TriggerFunctionMapping.ParseIntArray(value), Is.EqualTo(expected));
    }

    [TestCase("1,x,3")]
    [TestCase("abc")]
    [TestCase("1-")]
    [TestCase("-")]
    public void ABadPartThrowsInsteadOfDroppingIt(string value) {
        Assert.Throws<System.FormatException>(() => TriggerFunctionMapping.ParseIntArray(value));
    }
}
