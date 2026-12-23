using System;
using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.Util;

// The way a player may go in 10 seconds beside the bound of one second (MoveWindow.Spend), and the checks that only log:
// a rise with nothing behind it (ClimbWatch) and a long step (MoveWindow.LongStepFrom).
public class MoveBudgetTests {
    private static readonly float Walk = MoveRules.FootPerSecond(ActorState.Walk, 100);

    // Goes at speed for so long, a position each 100 ms, the line held up for the first stall ms of each 30 s. When it is found, or null.
    private static int? Found(float speed, int seconds, float perSecond, int stall = 0, Action<MoveWindow, int> each = null) {
        var window = new MoveWindow();
        window.Entered(0);
        var lag = new LagBudget();
        for (int t = 0; t <= seconds * 1000; t += 100) {
            each?.Invoke(window, t);
            long now = t % 30_000 < stall ? t - t % 30_000 + stall : t;
            if (window.Add(t, new Vector3(t * speed / 1000f, 0, 0), now, lag, false, MoveRules.MaxDistance, perSecond) != null) {
                Assert.That(window.OverBudget, Is.True);
                return t;
            }
        }
        return null;
    }

    [TestCase(0)]
    [TestCase(1500)]
    [TestCase(3000)]
    [TestCase(5000)]
    [TestCase(10_000)]
    [TestCase(20_000)]
    public void AWalk_NeverRunsOut(int stall) {
        Assert.That(Found(350, 600, Walk, stall), Is.Null);
    }

    [TestCase(ActorState.Glide, 700)]
    [TestCase(ActorState.SwimDash, 540)]
    [TestCase(ActorState.Swim, 350)]
    public void TheFastestOfAState_NeverRunsOut(ActorState state, float speed) {
        Assert.That(Found(speed, 600, MoveRules.FootPerSecond(state, 100), 5000), Is.Null);
        Assert.That(Found(speed * 1.5f, 600, MoveRules.FootPerSecond(state, 150), 5000), Is.Null, "with move speed 150");
    }

    [Test]
    public void SwimmingWithTheSwimAbility_NeverRunsOut() {
        Assert.That(MoveRules.FootPerSecond(ActorState.SwimDash, 100, 0.55), Is.EqualTo(540 * 1.55f * 1.25f).Within(0.1f));
        Assert.That(MoveRules.FootPerSecond(ActorState.Walk, 100, 0.55), Is.EqualTo(Walk), "in the water only");
        Assert.That(Found(540 * 1.55f, 600, MoveRules.FootPerSecond(ActorState.SwimDash, 100, 0.55), 5000), Is.Null);
    }

    // A line that stands still while the player goes from a walk into a glide: the first position is a walk's.
    [Test]
    public void AGlideWithinASilence_IsTaken() {
        var window = new MoveWindow();
        var lag = new LagBudget();
        float glide = MoveRules.FootPerSecond(ActorState.Glide, 100), x = 0;
        for (int t = 0; t <= 30_000; t += 100) {
            bool glides = t > 11_000;
            x += glides ? 70 : 35;
            long now = t is >= 10_000 and < 25_000 ? 25_000 : t;
            Assert.That(window.Add(t, new Vector3(x, 0, 0), now, lag, false, MoveRules.MaxDistance, glides ? glide : Walk), Is.Null, $"at {t}");
        }
    }

    // A mount's positions of 5 s at once from a clock taken for a fast one: the silence before them is their time.
    [Test]
    public void ASilence_CountsForAFastClockToo() {
        var window = new MoveWindow();
        for (int t = 0; t <= 20_000; t += 100) {
            long now = t is >= 10_000 and < 15_000 ? 15_000 : t;
            Assert.That(window.Add(t, new Vector3(t * 1.7f, 0, 0), now, new LagBudget(), true, 2800, 2125), Is.Null, $"at {t}");
        }
    }

    // What a mount's budget had left is not a walker's.
    [Test]
    public void AMountsBudget_IsGoneAfterIt() {
        var window = new MoveWindow();
        int t = 0;
        for (; t <= 5000; t += 100) window.Add(t, Vector3.Zero, t, perSecond: 2125);
        for (; t <= 9000; t += 100) window.Add(t, Vector3.Zero, t, perSecond: Walk);
        Assert.That(window.BudgetLeft, Is.LessThanOrEqualTo(Walk * 10));
    }

    // Far below the bound of a second, which leaves room for skills.
    [TestCase(700, 20)]
    [TestCase(1050, 10)]
    [TestCase(1700, 5)]
    public void AFastWalk_IsFoundInTime(float speed, int withinSeconds) {
        Assert.That(Found(speed, 60, Walk), Is.LessThanOrEqualTo(withinSeconds * 1000));
    }

    // A dash of 450 each three seconds on top of a walk.
    [Test]
    public void TheWaysOfSkills_AreOnTop() {
        float x = 0;
        var window = new MoveWindow();
        for (int t = 0; t <= 600_000; t += 100) {
            x += 35;
            if (t % 3000 == 0) {
                window.Allow(450, t);
                x += 450;
            }
            Assert.That(window.Add(t, new Vector3(x, 0, 0), t, new LagBudget(), perSecond: Walk), Is.Null, $"at {t}");
        }
    }

    // What the skills add does not pile up beyond MoveRules.BudgetKnownMax.
    [Test]
    public void SkillsThatGoNowhere_DoNotSaveUpWay() {
        int? found = Found(700, 120, Walk, 0, (window, t) => {
            if (t < 60_000) window.Allow(0.001f + 450, t);
        });
        Assert.That(found, Is.Not.Null);
        Assert.That(found, Is.LessThan(90_000));
    }

    [Test]
    public void AfterAFind_TheBudgetStartsAgainWithASecond() {
        var window = new MoveWindow();
        float x = 0;
        int t = 0;
        while (window.Add(t += 100, new Vector3(x += 105, 0, 0), t, new LagBudget(), perSecond: Walk) == null) { }
        Assert.That(window.BudgetLeft, Is.EqualTo(Walk));
        window.PulledBack(new Vector3(x -= 105, 0, 0), t);
        for (int i = 0; i < 600; i++) {
            Assert.That(window.Add(t += 100, new Vector3(x += 35, 0, 0), t, new LagBudget(), perSecond: Walk), Is.Null, "an honest walk after it");
        }
    }

    [Test]
    public void ARiseWithinASecond_IsNamedOnceInALogTime() {
        var climb = new ClimbWatch();
        Assert.That(climb.Add(0, 0, 0), Is.Null);
        Assert.That(climb.Add(500, 460, 500), Is.Null, "a jump");
        Assert.That(climb.Add(900, 901, 900), Is.EqualTo(901));
        Assert.That(climb.Add(1000, 2000, 1000), Is.Null, "logged a moment ago");
        Assert.That(climb.Add(20_000, 3000, 20_000), Is.Null, "slower than a second");
        climb.Clear();
        Assert.That(climb.Add(20_100, 9000, 20_100), Is.Null, "the server or a map object moved it up");
        Assert.That(climb.Add(20_200, 9901, 20_200), Is.EqualTo(901));
    }

    [Test]
    public void ALongStep_IsOneThatNothingExplains() {
        var window = new MoveWindow();
        window.Add(0, Vector3.Zero, 0, perSecond: Walk);
        window.Add(100, new Vector3(35, 0, 0), 100, perSecond: Walk);
        Assert.That(window.LongStepFrom, Is.Null);
        window.Add(200, new Vector3(735, 0, 0), 200, perSecond: Walk);
        Assert.That(window.LongStepFrom, Is.EqualTo(new Vector3(35, 0, 0)));
        window.Add(2200, new Vector3(1435, 0, 0), 2200, perSecond: Walk);
        Assert.That(window.LongStepFrom, Is.Null, "a time without positions");
        window.Allow(700, 2200);
        window.Add(2300, new Vector3(2135, 0, 0), 2300, perSecond: Walk);
        Assert.That(window.LongStepFrom, Is.Null, "a skill's way");
    }
}
