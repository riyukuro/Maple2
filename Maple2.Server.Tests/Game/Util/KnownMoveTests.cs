using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Numerics;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.Util;

// What the move check (MoveWindow) knows of the moves the server makes or allows itself: pushes, skills, its own moves
// of the player, a faster bound that has just ended, and positions held up on the line.
public class KnownMoveTests {
    private static MoveWindow Walked(out float x, float perStep = 35f, float bound = MoveRules.MaxDistance) {
        var window = new MoveWindow();
        x = 0;
        for (int t = 0; t <= 2000; t += 100) {
            x += perStep;
            Assert.That(window.Add(t, new Vector3(x, 0, 0), t, new LagBudget(), maxDistance: bound), Is.Null);
        }
        return window;
    }

    // The longest push in KMS2 is 2,000: beyond the bound with the walk before it.
    [TestCase(0, 0, false)]
    [TestCase(2000, 0, true)]
    [TestCase(2000, 4000, false)]
    [TestCase(300, 0, false)]
    public void APushTheServerSent_IsTakenForItsTime(float push, int late, bool taken) {
        MoveWindow window = Walked(out float x);
        window.Allow(push, 2000);
        for (int t = 2100; t <= 2000 + late; t += 100) {
            window.Add(t, new Vector3(x += 35, 0, 0), t);
        }
        Assert.That(window.Add(2100 + late, new Vector3(x + 2000, 0, 0), 2100 + late) == null, Is.EqualTo(taken));
    }

    // Three ways of 450 within the window are inside the room the bound has: no higher bound for them.
    [Test]
    public void KnownMovesWithinTheRoom_DoNotRaiseTheBound() {
        MoveWindow window = Walked(out float x);
        for (int i = 0; i < 3; i++) window.Allow(450, 2000);
        Assert.That(window.Add(2100, new Vector3(x + 1900, 0, 0), 2100), Is.Not.Null);
    }

    [TestCase(1, 700, 100, 700)]
    [TestCase(4, 700, 2500, 2500)]
    [TestCase(1, float.NaN, 2500, 0)]
    public void APushGoesItsDistance_OrToTheHit(int type, float distance, float toHit, float expected) {
        Assert.That(MoveRules.PushDistance(type, distance, toHit), Is.EqualTo(expected));
    }

    // Off a fast mount the window still has its positions.
    [Test]
    public void TheHigherBoundOfAMomentAgo_StillCounts() {
        MoveWindow window = Walked(out float x, 200, 2800);
        Assert.That(window.Add(2100, new Vector3(x + 200, 0, 0), 2100, new LagBudget()), Is.Null);
        for (int t = 2200; t <= 6000; t += 100) {
            window.Add(t, new Vector3(x + 200, 0, 0), t, new LagBudget());
        }
        Assert.That(window.Add(6100, new Vector3(x + 2300, 0, 0), 6100, new LagBudget()), Is.Not.Null, "long after it");
    }

    // A line that stands still for 5 s and then brings all its positions at once, at the highest move speed.
    [Test]
    public void PositionsHeldUpForFiveSeconds_AreTaken() {
        var window = new MoveWindow();
        var lag = new LagBudget();
        for (int t = 0; t <= 60_000; t += 100) {
            long now = t % 30_000 < 5000 ? t - t % 30_000 + 5000 : t;
            Assert.That(window.Add(t, new Vector3(t * 0.595f, 0, 0), now, lag, false, MoveRules.FootMaxDistance(170)), Is.Null, $"at {t}");
        }
    }

    // The same positions from a clock found to run fast: the arrivals alone count.
    [Test]
    public void PositionsOfAFastClock_AreMeasuredByTheirArrival() {
        var window = new MoveWindow();
        int found = 0;
        for (int t = 0; t <= 6000; t += 100) {
            found += window.Add(t, new Vector3(t * 0.35f, 0, 0), 1000 + t / 10, new LagBudget(), true) != null ? 1 : 0;
        }
        Assert.That(found, Is.GreaterThan(0));
    }

    [Test]
    public void AfterAServerMove_LatePositionsFromTheOldPlaceAreTaken_AndTheNewPlaceCounts() {
        MoveWindow window = Walked(out float x);
        var to = new Vector3(20_000, 0, 0);
        window.ServerMoved(2000, to);
        for (int t = 2100; t <= 6000; t += 100) {
            Assert.That(window.Add(t, new Vector3(x += 35, 0, 0), t), Is.Null, $"held up from the old place at {t}");
        }
        Assert.That(window.Add(6100, to + new Vector3(100, 0, 0), 6100), Is.Null);
        Assert.That(window.Add(6200, new Vector3(x, 0, 0), 6200), Is.Not.Null, "back at the old place");
    }

    // Within the grace time a third place is not passed on (Elsewhere); after it a player that is at neither place is put where the server moved it.
    [Test]
    public void AfterAServerMove_AThirdPlaceIsPutBackToTheNewOne() {
        MoveWindow window = Walked(out float _);
        var to = new Vector3(20_000, 0, 0);
        window.ServerMoved(2000, to);
        Assert.That(window.Add(2100, new Vector3(0, 30_000, 0), 2100), Is.Null);
        Assert.That(window.Elsewhere, Is.True);
        Assert.That(window.Near(new Vector3(0, 30_000, 0), 2100), Is.False, "its early copy");
        Assert.That(window.Add(4100, new Vector3(0, 30_000, 0), 4100), Is.EqualTo(to));
    }

    [Test]
    public void AClientThatNeverFollowsAServerMove_IsPutThereInTheEnd() {
        MoveWindow window = Walked(out float x);
        var to = new Vector3(20_000, 0, 0);
        window.ServerMoved(2000, to);
        Vector3? back = null;
        for (int t = 2100; back == null && t <= 20_000; t += 100) {
            back = window.Add(t, new Vector3(x, 0, 0), t);
        }
        Assert.That(back, Is.EqualTo(to));
    }

    // Next to the npc the player holds on to: no distance is too far, and the next position is measured from there.
    [Test]
    public void ACarriedPlayer_IsMeasuredFromWhereItIsLetGo() {
        MoveWindow window = Walked(out float _);
        window.Carried(2100, new Vector3(5000, 0, 0), 2100);
        Assert.That(window.Add(2200, new Vector3(5100, 0, 0), 2200), Is.Null);
        Assert.That(window.Add(2300, new Vector3(0, 0, 0), 2300), Is.Not.Null);
    }

    // A silence after a server move is no way of 1,800 for each second of it.
    [Test]
    public void SilenceAfterAServerMove_IsNoFreeWay() {
        MoveWindow window = Walked(out float _);
        var to = new Vector3(20_000, 0, 0);
        window.ServerMoved(2000, to);
        Assert.That(window.Add(14_000, to + new Vector3(0, 15_000, 0), 14_000, perSecond: MoveRules.WalkPerSecond), Is.EqualTo(to));
    }

    // Nor is a place far from the old one a late position from there: those are a walk away at the most.
    [Test]
    public void SomeSecondsAfterAServerMove_AFarPlaceIsNotTheOldOne() {
        MoveWindow window = Walked(out float x);
        var to = new Vector3(20_000, 0, 0);
        window.ServerMoved(2000, to);
        Assert.That(window.Add(7000, new Vector3(x, 6000, 0), 7000, perSecond: MoveRules.WalkPerSecond), Is.EqualTo(to));
    }

    // Casts and pushes one after another do not add up for ever: each counts for its own time.
    [Test]
    public void KnownMovesOfLongAgo_AreGone() {
        var window = new MoveWindow();
        for (int t = 0; t <= 60_000; t += 100) {
            if (t % 2000 == 0) window.Allow(450, t);
            Assert.That(window.Add(t, Vector3.Zero, t), Is.Null);
        }
        Assert.That(window.Add(60_100, new Vector3(3000, 0, 0), 60_100), Is.Not.Null);
    }

    // More at once than are kept: the longest stay.
    [Test]
    public void AmongManyKnownMoves_TheLongestCount() {
        MoveWindow window = Walked(out float x);
        window.Allow(2000, 2000);
        for (int i = 0; i < 40; i++) window.Allow(1, 2000);
        Assert.That(window.Add(2100, new Vector3(x + 2100, 0, 0), 2100), Is.Null);
    }

    // Only the actor the player already goes with places it.
    [Test]
    public void AnotherNpc_IsNotTheOneThePlayerGoesWith() {
        MoveWindow window = Walked(out float _);
        Assert.That(window.GoesWith(7, 2100), Is.False);
        window.Carried(2100, new Vector3(500, 0, 0), 2100, 7);
        Assert.That(window.GoesWith(7, 2200), Is.True);
        Assert.That(window.GoesWith(8, 2200), Is.False);
        Assert.That(window.GoesWith(7, 20_000), Is.False, "long ago");
    }

    [TestCase(1200f, 2f, 0, 600f)]
    [TestCase(1200f, 2f, 1, 1200f)]
    [TestCase(1200f, 0f, 0, 0f)]
    [TestCase(-1200f, 2f, 0, 600f)]
    public void AMapObjectGoesItsDistanceInItsTime(float distance, float duration, int round, float speed) {
        Assert.That(MoveRules.ObjectSpeed(distance, duration, round), Is.EqualTo(speed));
    }

    private static SkillMetadataLevel Cast(float move, float keyMove, int loops, float target, bool useMove) {
        var level = (SkillMetadataLevel) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataLevel));
        return level with {
            AutoTargeting = new SkillMetadataAutoTargeting(0, target, 0, useMove),
            Motions = [new SkillMetadataMotion(new SkillMetadataMotionProperty("", 1, move, false, KeyMove: keyMove, LoopCount: loops), [], new Dictionary<string, byte>())],
        };
    }

    [TestCase(450, 0, 0, 0, false, 450)]
    [TestCase(0, 600, 0, 0, false, 600)]
    [TestCase(450, 0, 0, 1200, true, 1200, Description = "all the way to the target")]
    [TestCase(450, 0, 0, 1200, false, 450)]
    [TestCase(0, 600, 48, 0, false, 2400)]
    [TestCase(-300, 0, 0, 0, false, 300)]
    public void ACastMovesItsCaster(float move, float keyMove, int loops, float target, bool useMove, float way) {
        Assert.That(MoveRules.CastDistance(Cast(move, keyMove, loops, target, useMove)), Is.EqualTo(way));
    }

    // A client whose ticks stand still: its positions never leave the window by their ticks.
    [Test]
    public void TicksThatStandStill_DoNotKeepEveryPosition() {
        var window = new MoveWindow();
        for (int i = 0; i < 10_000; i++) {
            Assert.That(window.Add(1000, new Vector3(i % 2, 0, 0), i * 10, new LagBudget()), Is.Null);
        }
        Assert.That(window.Count, Is.LessThanOrEqualTo(4096));
        Assert.That(window.Add(1000, new Vector3(3000, 0, 0), 100_010, new LagBudget()), Is.Not.Null);
    }
}
