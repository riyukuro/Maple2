using Maple2.Model.Validators;

namespace Maple2.Server.Tests.Validators;

public class EventSaleRulesTests {
    // A plot's cost under a sale event, rounded up in whole numbers. The first five were one off in single floats.
    [TestCase(5000, 2800, 3600)]
    [TestCase(50000, 4000, 30000)]
    [TestCase(500000, 1600, 420000)]
    [TestCase(1000000, 1600, 840000)]
    [TestCase(15000000, 900, 13650000)]
    [TestCase(1001, 5000, 501)] // an uneven one goes up
    [TestCase(int.MaxValue, 1, 2147268899)]
    [TestCase(5000, 0, 5000)]
    [TestCase(5000, -100, 5000)]
    [TestCase(5000, 10000, 0)]
    [TestCase(5000, 20000, 0)]
    [TestCase(0, 5000, 0)]
    public void PlotSaleCost(int cost, int rate, int expected) {
        Assert.That(EventSaleRules.PlotSaleCost(cost, rate), Is.EqualTo(expected));
    }
}
