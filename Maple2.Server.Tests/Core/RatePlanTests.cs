using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Server.Core.Rates;

namespace Maple2.Server.Tests.Core;

// The numbers of the server's rates: at 100 percent every amount is the one that came in.
public class RatePlanTests {
    // Fails the test on every number it is asked for.
    private sealed class NoChance : Random {
        public override int Next(int maxValue) => throw new InvalidOperationException("no chance was to be taken");
    }

    private sealed class Fixed(int value) : Random {
        public override int Next(int maxValue) => value;
    }

    [Test]
    public void At100_EveryAmountIsUntouched() {
        foreach (long amount in new[] { long.MinValue, -1, 0, 1, 99, 1234567, long.MaxValue }) {
            Assert.That(RateSet.Apply(amount, 100), Is.EqualTo(amount));
        }
        foreach (int amount in new[] { int.MinValue, -1, 0, 1, int.MaxValue }) {
            Assert.That(RateSet.Apply(amount, 100), Is.EqualTo(amount));
        }
        foreach (double factor in new[] { 0d, 1d + 40 / 1000.0, 0.1 + 0.2 }) {
            Assert.That(BitConverter.DoubleToInt64Bits(RateSet.Apply(factor, 100)), Is.EqualTo(BitConverter.DoubleToInt64Bits(factor)));
        }
    }

    [TestCase(100L, 250, 250L)]
    [TestCase(3L, 150, 4L)]
    [TestCase(3L, 10, 1L)]
    [TestCase(0L, 10000, 0L)]
    [TestCase(-50L, 200, -50L)]
    [TestCase(long.MaxValue, 200, long.MaxValue)]
    public void AnAmount_AtARate(long amount, int percent, long expected) {
        Assert.That(RateSet.Apply(amount, percent), Is.EqualTo(expected));
    }

    [Test]
    public void AnIntAmount_DoesNotRunOver() {
        Assert.That(RateSet.Apply(int.MaxValue, 300), Is.EqualTo(int.MaxValue));
        Assert.That(RateSet.Apply(7, 200), Is.EqualTo(14));
        Assert.That(RateSet.Apply(1.04, 200), Is.EqualTo(2.08).Within(1e-12));
    }

    // "m" is mesos, the others items.
    private static (List<string> Kept, int Rolls) Rolled(int percent, Random random) {
        int rolls = 0;
        IEnumerable<string> kept = RateSet.Roll<string>(percent, random, () => {
            rolls++;
            return ["m", $"item{rolls}"];
        }, item => item == "m");
        return (kept.ToList(), rolls);
    }

    [Test]
    public void At100_ABoxIsRolledOnce_AndNoChanceIsTaken() {
        ICollection<string> box = ["m", "item"];
        int rolls = 0;
        IEnumerable<string> kept = RateSet.Roll<string>(100, new NoChance(), () => {
            rolls++;
            return box;
        }, _ => throw new InvalidOperationException("not asked"));

        Assert.That(kept, Is.SameAs(box));
        Assert.That(rolls, Is.EqualTo(1));
    }

    [Test]
    public void AWholeRate_RollsTheBoxSoOften_AndItsMesosOnce() {
        (List<string> kept, int rolls) = Rolled(300, new NoChance());

        Assert.That(rolls, Is.EqualTo(3));
        Assert.That(kept, Is.EqualTo(new[] { "m", "item1", "item2", "item3" }));
    }

    [TestCase(49, 3)]
    [TestCase(50, 2)]
    public void TheRestOfARate_IsAChance(int drawn, int expected) {
        (List<string> kept, int rolls) = Rolled(250, new Fixed(drawn));

        Assert.That(rolls, Is.EqualTo(expected));
        Assert.That(kept.Count(item => item == "m"), Is.EqualTo(1));
        Assert.That(kept, Has.Count.EqualTo(1 + expected));
    }

    // Fewer drops do not take the mesos.
    [TestCase(29, "m,item1")]
    [TestCase(30, "m")]
    public void UnderOne_TheItemsAreAChance_AndTheMesosStay(int drawn, string expected) {
        Assert.That(string.Join(",", Rolled(30, new Fixed(drawn)).Kept), Is.EqualTo(expected));
    }

    [Test]
    public void AnEvent_StandsInFromItsStartUntilItsEnd() {
        DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var always = new RateSet(200, 100, 100, 100);
        var weekend = new RateSet(300, 300, 300, 300);
        var plan = new RatePlan(always, new RateEvent(weekend, start, start.AddHours(1)));

        Assert.Multiple(() => {
            Assert.That(plan.At(start.AddSeconds(-1)), Is.EqualTo(always));
            Assert.That(plan.At(start), Is.EqualTo(weekend));
            Assert.That(plan.At(start.AddHours(1).AddSeconds(-1)), Is.EqualTo(weekend));
            Assert.That(plan.At(start.AddHours(1)), Is.EqualTo(always));
        });
    }

    [Test]
    public void ThePlan_ComesOverTheWireAsItIs() {
        DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var plan = new RatePlan(new RateSet(200, 150, 125, 110), new RateEvent(new RateSet(1, 2, 3, 4), start, start.AddHours(1)));

        Assert.That(RatesWire.Plan(RatesWire.State(plan, start)), Is.EqualTo(plan));
        Assert.That(RatesWire.Plan(RatesWire.State(RatePlan.One, start)), Is.EqualTo(RatePlan.One));
        // A World that says nothing, or only a part.
        Assert.That(RatesWire.Plan(null), Is.EqualTo(RatePlan.One));
        Assert.That(RatesWire.Plan(new Maple2.RatesState()), Is.EqualTo(RatePlan.One));
    }

    [TestCase(100, "1x")]
    [TestCase(150, "1.5x")]
    [TestCase(125, "1.25x")]
    [TestCase(1000, "10x")]
    public void ARate_IsWrittenAsTimes(int percent, string expected) {
        Assert.That(RateSet.Times(percent), Is.EqualTo(expected));
    }
}
