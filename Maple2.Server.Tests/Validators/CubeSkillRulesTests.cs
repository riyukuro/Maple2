using System;
using Maple2.Model.Validators;

namespace Maple2.Server.Tests.Validators;

public class CubeSkillRulesTests {
    private static readonly TimeSpan Global = TimeSpan.FromSeconds(10);

    // A map with a cubeSkillIntervalTime ticks its cube skills at that many seconds (02000311 at 0.4).
    [Test]
    public void MapIntervalReplacesTheGlobalOne() {
        Assert.That(CubeSkillRules.Interval(0.4f, Global), Is.EqualTo(TimeSpan.FromSeconds(0.4f)));
        Assert.That(CubeSkillRules.Interval(1f, Global), Is.EqualTo(TimeSpan.FromSeconds(1)));
    }

    // A map without one ticks at the global interval.
    [Test]
    public void NoMapIntervalKeepsTheGlobalOne() {
        Assert.That(CubeSkillRules.Interval(0f, Global), Is.EqualTo(Global));
    }

    // The client raises a value that is not 0 to at least 0.1 second (fielddata.cpp:719-720).
    [Test]
    public void TinyIntervalIsRaisedToATenthOfASecond() {
        Assert.That(CubeSkillRules.Interval(0.05f, Global), Is.EqualTo(TimeSpan.FromSeconds(0.1f)));
        Assert.That(CubeSkillRules.Interval(-1f, Global), Is.EqualTo(TimeSpan.FromSeconds(0.1f)));
    }
}
