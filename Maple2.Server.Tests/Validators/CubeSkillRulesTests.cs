using System;
using Maple2.Model.Validators;

namespace Maple2.Server.Tests.Validators;

public class CubeSkillRulesTests {
    private static readonly TimeSpan Global = TimeSpan.FromSeconds(10);

    // A map with a cubeSkillIntervalTime ticks its cube skills at that many seconds (82000000 at 0.4).
    [Test]
    public void MapIntervalReplacesTheGlobalOne() {
        Assert.That(CubeSkillRules.Interval(0.4f, Global), Is.EqualTo(TimeSpan.FromMilliseconds(400)));
        Assert.That(CubeSkillRules.Interval(1f, Global), Is.EqualTo(TimeSpan.FromSeconds(1)));
    }

    // 02010060 ticks at 0.7 second: 700 milliseconds, not the 699 a truncated float gives.
    [Test]
    public void IntervalIsWholeMilliseconds() {
        Assert.That(CubeSkillRules.Interval(0.7f, Global), Is.EqualTo(TimeSpan.FromMilliseconds(700)));
        Assert.That((int) CubeSkillRules.Interval(0.7f, Global).TotalMilliseconds, Is.EqualTo(700));
        Assert.That(CubeSkillRules.Interval(0.3f, Global), Is.EqualTo(TimeSpan.FromMilliseconds(300)));
    }

    // A map without one ticks at the global interval.
    [Test]
    public void NoMapIntervalKeepsTheGlobalOne() {
        Assert.That(CubeSkillRules.Interval(0f, Global), Is.EqualTo(Global));
    }

    // The client raises a value that is not 0 to at least 0.1 second (fielddata.cpp:719-720).
    [Test]
    public void TinyIntervalIsRaisedToATenthOfASecond() {
        Assert.That(CubeSkillRules.Interval(0.05f, Global), Is.EqualTo(TimeSpan.FromMilliseconds(100)));
        Assert.That(CubeSkillRules.Interval(-1f, Global), Is.EqualTo(TimeSpan.FromMilliseconds(100)));
    }
}
