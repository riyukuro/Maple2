using System.Collections.Generic;
using Maple2.Model.Enum;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// Perfect guard (abp) and piercing (pen) are rates in thousandths themselves (the client's special ability table types
// both as valueType 2): a buff's abprate or penrate adds that rate, as an item's rate option does. Before, it took that
// share of the stat's total like any other rate, so it gave nothing without an item line: Berserker 10200181's
// abprate 1 gave perfect guard 0, and Knight 10100122's 0.11 on a 138 shield 153.
public class StatThousandthsRateTests {
    private static Stats Rebuilt(BasicAttribute attribute, long itemValue, float buffRate) {
        var stats = new Stats(new Dictionary<BasicAttribute, long> { { BasicAttribute.Health, 1000 } }, JobCode.Newbie);
        stats[attribute].AddTotal(itemValue);
        StatsManager.AddStatus(stats, DisabledBuffTests.Effect(1, rates: new Dictionary<BasicAttribute, float> { { attribute, buffRate } }).Status, 1);
        stats.Total();
        return stats;
    }

    [TestCase(BasicAttribute.PerfectGuard, 0, 1f, 1000)] // 10200181: a full guard on its own
    [TestCase(BasicAttribute.PerfectGuard, 138, 0.11f, 248)] // 10100122 lv1 on a 138 knight shield
    [TestCase(BasicAttribute.Piercing, 0, 0.08f, 80)] // penrate 0.08: the client's pen 80
    [TestCase(BasicAttribute.Piercing, 50, 0.016f, 66)]
    public void AThousandthsRateAddsToTheStat(BasicAttribute attribute, long itemValue, float buffRate, long total) {
        Assert.That(Rebuilt(attribute, itemValue, buffRate)[attribute].Total, Is.EqualTo(total));
    }

    // Any other basic rate still takes its share of the total.
    [Test]
    public void AnotherRateTakesItsShareOfTheTotal() {
        Assert.That(Rebuilt(BasicAttribute.Defense, 200, 0.1f)[BasicAttribute.Defense].Total, Is.EqualTo(220));
    }
}
