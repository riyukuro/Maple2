using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// An npc's crit rate: clamp(critRate x 5.3 x 0.015 / (res x 2), 0, 0.5), a resistance of 0 or less counting as 1 as in
// the player's rate.
public class NpcCriticalRateTests {
    private static float Rate(long critRate, long res) => Maple2.Server.Game.LuaFunctions.Lua.CalcNpcCritRate(0, critRate, res);

    // Crit rate 100, resistance 50: 530 x 0.015 / 100.
    [Test]
    public void Plain() {
        Assert.That(Rate(100, 50), Is.EqualTo(0.0795f).Within(1e-6f));
    }

    // Crit rate 10 against no resistance: 53 x 0.015 / 2 (the division by 0 gave the 0.5 cap).
    [Test]
    public void NoResistanceCountsAsOne() {
        Assert.That(Rate(10, 0), Is.EqualTo(0.3975f).Within(1e-6f));
    }

    // No crit rate against no resistance is no crit (0 / 0 gave NaN).
    [Test]
    public void NoRateAgainstNoResistanceIsZero() {
        Assert.That(Rate(0, 0), Is.EqualTo(0f));
    }

    // A resistance of -5 counts as 1 (the division by -10 gave 0).
    [Test]
    public void NegativeResistanceCountsAsOne() {
        Assert.That(Rate(10, -5), Is.EqualTo(0.3975f).Within(1e-6f));
    }
}
