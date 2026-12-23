using System;
using System.Collections.Generic;
using System.Numerics;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.Util;

public class CastTimingTests {
    // inputcombo 0.6 s at speed 1: the next cast of another skill is taken from 500 ms on.
    private const long Required = 500;

    private static SkillCastRules.LastMotion Motion(long serverTick, int castTick) {
        return new SkillCastRules.LastMotion(10, 0.6f, 0.6f, 1f, 100, serverTick, castTick);
    }

    // Sends casts (client tick, arrival) through the motion check of one session; returns how many are refused.
    // A refused cast is not kept as the last one, as in the handler with enforce set.
    private static int Refused(IEnumerable<(int Tick, long Arrival)> casts, LagBudget lag, ClockRate? clock = null) {
        SkillCastRules.LastMotion? last = null;
        int refused = 0;
        foreach ((int tick, long arrival) in casts) {
            clock?.Add(tick, arrival);
            long need = last is { } l ? SkillCastRules.MotionShortfall(l, 11, false, 100, tick, arrival, clock?.Holds(tick, arrival, SkillCastRules.HeldUpMs) ?? false) : 0;
            if (SkillCastRules.TimingRefusal(need, clock?.IsFast(arrival) ?? false, lag, arrival) != null) {
                refused++;
                continue;
            }
            last = Motion(arrival, tick);
        }
        return refused;
    }

    // An honest client casts every 500 ms; the link holds everything for holdMs once, then delivers it at once.
    private static List<(int, long)> Spike(long holdMs) {
        var casts = new List<(int, long)>();
        for (int t = 0; t <= 20_000; t += 500) {
            bool held = t >= 5000 && t < 5000 + holdMs;
            casts.Add((t, held ? 5000 + holdMs : t));
        }
        return casts;
    }

    // The same stall with the time sync answer held up as long: the client sets its ticks to the server's number
    // when the answer arrives, so every tick from the end of the stall on lies holdMs lower.
    private static List<(int, long)> SpikeWithSync(long holdMs, int everyMs = 500) {
        var casts = new List<(int, long)>();
        for (int t = 0; t <= 20_000; t += everyMs) {
            bool held = t >= 5000 && t < 5000 + holdMs;
            casts.Add(((int) (t >= 5000 + holdMs ? t - holdMs : t), held ? 5000 + holdMs : t));
        }
        return casts;
    }

    [Test]
    public void ASpikeThatHoldsTheTimeSyncAnswerIsTaken() {
        foreach (long hold in new long[] { 300, 500, 1000, 2000 }) {
            var clock = new ClockRate(ClockRate.CastBoundMs, ClockRate.CastBackMs);
            clock.Start(0, 0);
            Assert.That(Refused(SpikeWithSync(hold), new LagBudget(), clock), Is.EqualTo(0), $"held {hold} ms");
            Assert.That(clock.IsFast(20_000), Is.False);
        }
        // Casts 700 ms apart: the tick after the stall lies ahead of the last one, by less than the motion needs.
        foreach (long hold in new long[] { 500, 1000, 2000 }) {
            var clock = new ClockRate(ClockRate.CastBoundMs, ClockRate.CastBackMs);
            clock.Start(0, 0);
            Assert.That(Refused(SpikeWithSync(hold, 700), new LagBudget(), clock), Is.EqualTo(0), $"held {hold} ms");
        }
    }

    [Test]
    public void ALongStallIsTakenWhenItsTicksAreOnTime() {
        foreach (long hold in new long[] { 2500, 3500, 5000 }) {
            var clock = new ClockRate(ClockRate.CastBoundMs, ClockRate.CastBackMs);
            clock.Start(0, 0);
            var lag = new LagBudget();
            Assert.That(Refused(Spike(hold), lag, clock), Is.EqualTo(0), $"held {hold} ms");
            Assert.That(lag.Level(5000 + hold), Is.EqualTo(LagBudget.CapacityMs), "nothing drawn");
        }
        // By the arrivals alone the budget is empty after 2 s.
        Assert.That(Refused(Spike(5000), new LagBudget()), Is.GreaterThan(0));
    }

    [Test]
    public void OldTicksGetNoMoreThanTheTimeHeldUp() {
        // Every 60 s the casts of the whole time come at once, each with the tick it could have been sent at.
        var casts = new List<(int, long)>();
        for (int t = 0; t < 600_000; t += 500) {
            casts.Add((t, (t / 60_000 + 1) * 60_000L));
        }
        var clock = new ClockRate(ClockRate.CastBoundMs, ClockRate.CastBackMs);
        clock.Start(0, 0);
        // Per burst: the first, 4 from the budget, 11 of the last 5 s.
        Assert.That(casts.Count - Refused(casts, new LagBudget(), clock), Is.InRange(1, 10 * 16));
    }

    // A client whose clock runs 5% fast, set right by a time sync each second (the server asks for one that often):
    // its casts on time by its own clock are taken, however long it plays, also with a delay that changes.
    [TestCase(0, 0)]
    [TestCase(200, 0)]
    [TestCase(500, 300)]
    public void AClockThatRunsFivePercentFastIsTaken(int delayMs, int jitterMs) {
        var random = new Random(5);
        var casts = new List<(int, long)>();
        long basis = 0;
        long lastArrival = 0;
        double nextCast = 500;
        int lastTick = 0;
        for (long now = 0; now < 1_200_000; now++) {
            if (now % 1000 == 0) {
                basis = now;
            }
            // The client's tick: the server's number at the last answer (one way late), its own clock since.
            double own = now * 1.05;
            if (own < nextCast) {
                continue;
            }
            nextCast = own + 500;
            lastTick = (int) (basis - delayMs + (now - basis) * 1.05);
            lastArrival = Math.Max(lastArrival, now + delayMs + random.Next(jitterMs + 1));
            casts.Add((lastTick, lastArrival));
        }
        var clock = new ClockRate(ClockRate.CastBoundMs, ClockRate.CastBackMs);
        clock.Start(0, 0);
        Assert.That(Refused(casts, new LagBudget(), clock), Is.EqualTo(0));
        Assert.That(clock.IsFast(lastArrival), Is.False);
    }

    [Test]
    public void ClockRateHoldsATickThatCanBeTheTimeSent() {
        var clock = new ClockRate(ClockRate.CastBoundMs, ClockRate.CastBackMs);
        Assert.That(clock.Holds(0, 0, 5000), Is.False, "nothing to measure from");
        clock.Start(0, 0);
        Assert.That(clock.Holds(4000, 4000, 5000), Is.False, "not measured yet");
        clock.Add(10_000, 10_200);
        Assert.That(clock.Holds(12_000, 12_000, 5000), Is.True);
        Assert.That(clock.Holds(12_000, 17_000, 5000), Is.True);
        Assert.That(clock.Holds(12_000, 17_001, 5000), Is.False, "too late");
        Assert.That(clock.Holds(13_000, 12_000, 5000), Is.True);
        Assert.That(clock.Holds(13_001, 12_000, 5000), Is.False, "ahead of the server's time");
        clock.Add(20_000, 12_000);
        Assert.That(clock.IsFast(12_000), Is.True);
        Assert.That(clock.Holds(20_000, 12_000, 5000), Is.False, "a fast clock");
    }

    [Test]
    public void SettingRefusesCooldownsUnlessItNamesAnotherMode() {
        foreach (string? unset in new[] { null, "", " ", "1", "unknown" }) {
            Assert.That(CastCheckSetting.Parse(unset), Is.EqualTo(CastCheckMode.Cooldown), $"'{unset}'");
        }
        foreach (string log in new[] { "log", " Log ", "off", "0", "false" }) {
            Assert.That(CastCheckSetting.Parse(log), Is.EqualTo(CastCheckMode.LogOnly), log);
        }
        Assert.That(CastCheckSetting.Parse("cooldown"), Is.EqualTo(CastCheckMode.Cooldown));
        Assert.That(CastCheckSetting.Parse("enforce"), Is.EqualTo(CastCheckMode.Enforce));
        Assert.That(CastCheckSetting.Parse(" Enforce "), Is.EqualTo(CastCheckMode.Enforce));
    }

    [Test]
    public void LagBudgetHoldsTwoSecondsAndRefillsOneInTen() {
        var lag = new LagBudget();
        Assert.That(lag.Level(1000), Is.EqualTo(2000));
        Assert.That(lag.TryDraw(1500, 1000), Is.True);
        Assert.That(lag.TryDraw(600, 1000), Is.False, "500 left");
        Assert.That(lag.Level(1000), Is.EqualTo(500), "a refused draw takes nothing");
        Assert.That(lag.TryDraw(600, 1999), Is.False);
        Assert.That(lag.TryDraw(600, 2000), Is.True, "100 ms back in 1 s");
        Assert.That(lag.Level(2000), Is.EqualTo(0));
        Assert.That(lag.Level(12_000), Is.EqualTo(1000));
        Assert.That(lag.Level(60_000), Is.EqualTo(2000), "never more than full");
        // Short steps add up.
        var slow = new LagBudget();
        Assert.That(slow.TryDraw(2000, 0), Is.True);
        for (long now = 3; now <= 1000; now += 3) {
            slow.Level(now);
        }
        Assert.That(slow.Level(1000), Is.EqualTo(100));
    }

    [Test]
    public void ShortfallIsMeasuredBetweenArrivals() {
        // On time by the arrivals: taken whatever the ticks say (a time sync that came late moves the ticks back).
        Assert.That(SkillCastRules.ArrivalShortfall(50_300, 50_000, 100_600, 100_000, Required), Is.EqualTo(0));
        Assert.That(SkillCastRules.ArrivalShortfall(58_000, 50_000, 100_500, 100_000, Required), Is.EqualTo(0));
        // Arrivals closer than the time needed: the time missing, whether the ticks say the client waited or lie
        // up to 2 s short of that (a time sync answer held up with the casts).
        Assert.That(SkillCastRules.ArrivalShortfall(50_499, 50_000, 100_100, 100_000, Required), Is.EqualTo(400));
        Assert.That(SkillCastRules.ArrivalShortfall(48_500, 50_000, 100_100, 100_000, Required), Is.EqualTo(400));
        Assert.That(SkillCastRules.ArrivalShortfall(48_499, 50_000, 100_100, 100_000, Required), Is.EqualTo(SkillCastRules.ClientRefused));
        Assert.That(SkillCastRules.ArrivalShortfall(50_500, 50_000, 100_100, 100_000, Required), Is.EqualTo(400));
        // The client's tick does not lengthen the time.
        Assert.That(SkillCastRules.ArrivalShortfall(58_000, 50_000, 100_000, 100_000, Required), Is.EqualTo(500));
        // A tick that runs back further draws nothing; on time by the arrivals it is taken.
        Assert.That(SkillCastRules.ArrivalShortfall(40_000, 50_000, 100_100, 100_000, Required), Is.EqualTo(SkillCastRules.ClientRefused));
        Assert.That(SkillCastRules.ArrivalShortfall(40_000, 50_000, 100_500, 100_000, Required), Is.EqualTo(0));
        // The 32-bit tick wraps.
        Assert.That(SkillCastRules.ArrivalShortfall(int.MinValue + 250, int.MaxValue - 250, 100_100, 100_000, Required), Is.EqualTo(400));
        Assert.That(SkillCastRules.ArrivalShortfall(int.MaxValue - 1000, int.MinValue + 1000, 100_100, 100_000, Required), Is.EqualTo(SkillCastRules.ClientRefused));
    }

    [Test]
    public void TimingDrawsFromTheBudgetOnce() {
        var lag = new LagBudget();
        Assert.That(SkillCastRules.TimingRefusal(0, false, lag, 0), Is.Null);
        Assert.That(SkillCastRules.TimingRefusal(1500, false, lag, 0), Is.Null);
        Assert.That(lag.Level(0), Is.EqualTo(500));
        Assert.That(SkillCastRules.TimingRefusal(501, false, lag, 0), Is.Not.Null);
        Assert.That(SkillCastRules.TimingRefusal(SkillCastRules.ClientRefused, false, lag, 0), Is.Not.Null);
        Assert.That(SkillCastRules.TimingRefusal(100, true, lag, 0), Is.Not.Null, "a fast clock draws nothing");
        Assert.That(lag.Level(0), Is.EqualTo(500));
    }

    [Test]
    public void OneSpikeIsTakenUpToTheBudget() {
        Assert.That(Refused(Spike(0), new LagBudget()), Is.EqualTo(0));
        Assert.That(Refused(Spike(500), new LagBudget()), Is.EqualTo(0));
        Assert.That(Refused(Spike(1000), new LagBudget()), Is.EqualTo(0));
        Assert.That(Refused(Spike(2000), new LagBudget()), Is.EqualTo(0));
        // 2 s held: four casts arrive with the one after them, four of the five 500 ms early: the whole budget.
        // 2.5 s and 3 s held: one and two casts more than the budget covers.
        Assert.That(Refused(Spike(2500), new LagBudget()), Is.EqualTo(1));
        Assert.That(Refused(Spike(3000), new LagBudget()), Is.EqualTo(2));
        // Two spikes of 2 s, 15 s apart: the second finds 1.5 s back.
        var lag = new LagBudget();
        Assert.That(Refused(Spike(2000), lag), Is.EqualTo(0));
        Assert.That(lag.Level(20_000), Is.LessThan(2000));
    }

    [Test]
    public void CastsFasterThanTheMotionGetTheBudgetOnce() {
        // Every 300 ms by its own ticks, arriving as sent: 200 ms from the budget each time.
        var casts = new List<(int, long)>();
        for (int t = 0; t < 60_000; t += 300) {
            casts.Add((t, t));
        }
        // 60 s: 120 casts are due by the arrivals, the budget and its refill give 8 s more (16 casts).
        Assert.That(200 - Refused(casts, new LagBudget()), Is.InRange(120, 137));
        // Ticks that fall with every cast get no more.
        casts.Clear();
        for (int i = 0; i < 200; i++) {
            casts.Add((1_000_000 - i * 1000, i * 300L));
        }
        Assert.That(200 - Refused(casts, new LagBudget()), Is.InRange(120, 137));
        var clock = new ClockRate(ClockRate.CastBoundMs, ClockRate.CastBackMs);
        clock.Start(1_000_000, 0);
        Assert.That(200 - Refused(casts, new LagBudget(), clock), Is.InRange(120, 137));
    }

    [Test]
    public void InflatedTicksGetTheBudgetOnce() {
        // Back to back, 50 ms apart, each tick 500 ms on: 450 ms from the budget each time.
        var casts = new List<(int, long)>();
        for (int i = 0; i < 200; i++) {
            casts.Add((i * 500, i * 50L));
        }
        var lag = new LagBudget();
        int refused = Refused(casts, lag);
        // 10 s: 20 casts are due by the arrivals, the budget and its refill give 3 s more (6 casts).
        Assert.That(200 - refused, Is.InRange(20, 27));
        // With the clock check the ticks are found fast once the first 5 s are over, and the arrivals alone count
        // from then on.
        var clock = new ClockRate(ClockRate.CastBoundMs);
        Assert.That(200 - Refused(casts, new LagBudget(), clock), Is.InRange(20, 27));
        Assert.That(clock.IsFast(10_000), Is.True);
    }

    [Test]
    public void ClockRateFindsTicksThatRunFast() {
        // An honest clock with packets up to 300 ms late is never fast.
        var clock = new ClockRate(ClockRate.CastBoundMs);
        var random = new Random(7);
        for (int t = 0; t < 600_000; t += 700) {
            Assert.That(clock.Add(t, t + random.Next(300)), Is.False);
        }
        // One packet 5 s late, the next on time again.
        Assert.That(clock.Add(600_700, 605_700), Is.False);
        Assert.That(clock.Add(606_000, 606_000), Is.False);
        // A time sync that came 3 s late: the ticks run 3 s behind for a while, then catch up.
        Assert.That(clock.Add(604_000, 607_000), Is.False);
        Assert.That(clock.Add(608_000, 608_000), Is.False);
        Assert.That(clock.IsFast(608_000), Is.False);

        // 2 % fast: inside the bound of 1 s in 30 s.
        clock = new ClockRate(ClockRate.CastBoundMs);
        for (int t = 0; t < 600_000; t += 500) {
            Assert.That(clock.Add(t + t / 50, t), Is.False);
        }
        // 5 % fast: found 20 s after the first 5 s, and named once while it lasts.
        clock = new ClockRate(ClockRate.CastBoundMs);
        int named = 0;
        long first = 0;
        for (int t = 0; t < 600_000; t += 500) {
            if (clock.Add(t + t / 20, t)) {
                named++;
                first = first == 0 ? t : first;
            }
        }
        Assert.That(first, Is.EqualTo(25_000));
        Assert.That(named, Is.EqualTo(1));
        Assert.That(clock.IsFast(600_000), Is.True);
        Assert.That(clock.IsFast(660_000), Is.False, "over a window after the last fast tick");
        // One jump ahead is fast for one window.
        clock = new ClockRate(ClockRate.CastBoundMs);
        clock.Add(0, 0);
        Assert.That(clock.Add(3000, 1000), Is.False, "the first 5 s are not measured");
        Assert.That(clock.Add(8000, 6000), Is.False);
        Assert.That(clock.Add(11_000, 7000), Is.True);
        Assert.That(clock.Add(12_000, 8000), Is.False);
        Assert.That(clock.IsFast(36_999), Is.True);
        Assert.That(clock.IsFast(37_000), Is.False);
    }

    [Test]
    public void ClockRateCountsATickThatJumpsBack() {
        var clock = new ClockRate(ClockRate.CastBoundMs, ClockRate.CastBackMs);
        clock.Start(0, 0);
        Assert.That(clock.Add(6000, 6000), Is.False);
        // A time sync answer held up for 2 s moves the ticks back by that much.
        Assert.That(clock.Add(4500, 6500), Is.False);
        Assert.That(clock.IsFast(6500), Is.False);
        // Further back than that: named once, and nothing is drawn for a window.
        Assert.That(clock.Add(2000, 7000), Is.True);
        Assert.That(clock.Add(-1000, 7500), Is.False);
        Assert.That(clock.IsFast(37_499), Is.True);
        Assert.That(clock.IsFast(37_500), Is.False);
        var lag = new LagBudget();
        Assert.That(SkillCastRules.TimingRefusal(SkillCastRules.ArrivalShortfall(-2000, -1000, 7600, 7500, Required), clock.IsFast(7600), lag, 7600), Is.Not.Null);
        Assert.That(lag.Level(7600), Is.EqualTo(LagBudget.CapacityMs), "a backward tick draws nothing");
        // The position syncs' measure has no such rule.
        clock = new ClockRate(ClockRate.SyncBoundMs);
        clock.Add(0, 0);
        clock.Add(9000, 6000);
        Assert.That(clock.Add(1000, 6500), Is.False);
    }

    [Test]
    public void ClockRateIsMeasuredFromTheSessionStart() {
        // The first cast comes 20 s into the session and 3 s late (a stall); the next ones come on time.
        var clock = new ClockRate(ClockRate.CastBoundMs, ClockRate.CastBackMs);
        clock.Start(1000, 0);
        Assert.That(clock.Add(21_000, 23_000), Is.False);
        for (int t = 21_500; t < 120_000; t += 500) {
            Assert.That(clock.Add(t, t - 1000), Is.False);
        }
        Assert.That(clock.IsFast(120_000), Is.False);
        // Measured from the first cast instead, the ticks after it look 3 s fast.
        clock = new ClockRate(ClockRate.CastBoundMs, ClockRate.CastBackMs);
        clock.Add(21_000, 23_000);
        Assert.That(clock.Add(29_500, 28_500), Is.True);
        // A clock that is fast from the start is found once the first 5 s of the session are over.
        clock = new ClockRate(ClockRate.CastBoundMs, ClockRate.CastBackMs);
        clock.Start(1000, 0);
        Assert.That(clock.Add(1000 + 20_000 + 4000, 20_000), Is.True);
    }

    [Test]
    public void RecentHighestKeepsAHigherValueForTheSlack() {
        const long slack = SkillCastRules.BuffStateSlackMs;
        var recent = new RecentHighest();
        Assert.That(recent.Highest(0), Is.EqualTo(long.MinValue), "none set");
        recent.Set(150, 0);
        recent.Set(130, 10_000);
        recent.Set(100, 10_500);
        Assert.That(recent.Highest(10_000 + slack), Is.EqualTo(150));
        Assert.That(recent.Highest(10_001 + slack), Is.EqualTo(130));
        Assert.That(recent.Highest(10_501 + slack), Is.EqualTo(100));
        // Set again to the same value: the time a value ended does not move.
        recent.Set(150, 20_000);
        recent.Set(100, 21_000);
        recent.Set(100, 22_000);
        Assert.That(recent.Highest(21_001 + slack), Is.EqualTo(100));
        recent.Set(200, 22_100);
        Assert.That(recent.Highest(22_100), Is.EqualTo(200), "a raise counts at once");
    }

    [Test]
    public void LogGateHoldsALineToOneInTenSeconds() {
        var gate = new LogGate();
        Assert.That(gate.Count(-5000), Is.EqualTo(1));
        Assert.That(gate.Count(-4000), Is.EqualTo(0));
        Assert.That(gate.Count(4999), Is.EqualTo(0));
        Assert.That(gate.Count(5000), Is.EqualTo(3));
        Assert.That(gate.Count(15_000), Is.EqualTo(1));
    }

    [Test]
    public void HeldIterationDrawsFromTheBudget() {
        // Loop 500 ms. The first iteration was held up 1.5 s, the next ones come on time: 1 s under the allowance.
        var lag = new LagBudget();
        var budget = new SkillHitBudget();
        budget.Open(0);
        Assert.That(budget.TakePoint(0, 0, held: true, count: 1, tick: 1500, intervalMs: 500, lag: lag), Is.True);
        Assert.That(budget.TakePoint(0, 1, held: true, count: 1, tick: 500, intervalMs: 500, lag: lag), Is.True);
        Assert.That(lag.Level(500), Is.EqualTo(1000));
        Assert.That(budget.TakePoint(0, 2, held: true, count: 1, tick: 1000, intervalMs: 500, lag: lag), Is.True, "counted on from the drawn one");
        Assert.That(lag.Level(1000), Is.EqualTo(1050));
        // Iterations sent at once: the budget runs out and they pay nothing.
        int paid = 0;
        for (int i = 3; i < 20; i++) {
            paid += budget.TakePoint(0, i, held: true, count: 1, tick: 1000, intervalMs: 500, lag: lag) ? 1 : 0;
        }
        Assert.That(paid, Is.EqualTo(2), "500 ms from the budget each, as long as it holds that");
        Assert.That(budget.Unenforced, Is.Null);
    }

    [Test]
    public void LogOnlyTakesWhatTheTimingChecksRefuse() {
        var budget = new SkillHitBudget();
        budget.Open(0);
        Assert.That(budget.TakePoint(0, 0, held: true, count: 5, tick: 0, maxCount: 3, intervalMs: 500), Is.False);
        Assert.That(budget.TakePoint(0, 0, held: true, count: 5, tick: 0, maxCount: 3, intervalMs: 500, enforce: false), Is.True);
        Assert.That(budget.Unenforced, Does.Contain("5 attacks"));
        Assert.That(budget.TakePoint(0, 1, held: true, count: 1, tick: 500, maxCount: 3, intervalMs: 500, enforce: false), Is.True);
        Assert.That(budget.Unenforced, Is.Null);
        Assert.That(budget.TakePoint(0, 2, held: true, count: 1, tick: 501, maxCount: 3, intervalMs: 2000, enforce: false), Is.True);
        Assert.That(budget.Unenforced, Is.Null, "inside the allowance");
        Assert.That(budget.TakePoint(0, 3, held: true, count: 1, tick: 502, maxCount: 3, intervalMs: 2000, enforce: false), Is.True);
        Assert.That(budget.Unenforced, Does.Contain("early"));
        // More than 20 attacks, and the packet order, are refused in either mode.
        Assert.That(budget.TakePoint(1, 0, held: true, count: SkillHitRules.MaxPointAttacks + 1, tick: 600, maxCount: 3, enforce: false), Is.False);
        Assert.That(budget.TakePoint(1, 0, held: true, count: 255, tick: 600, maxCount: 40, enforce: false), Is.False);
        Assert.That(budget.TakePoint(1, 0, held: true, count: SkillHitRules.MaxPointAttacks, tick: 600, maxCount: 3, enforce: false), Is.True);
        Assert.That(budget.TakePoint(0, 7, held: true, count: 1, tick: 9000, maxCount: 3, intervalMs: 500, enforce: false), Is.False);
    }

    [Test]
    public void MoveWindowIsNotShortenedByFastTicks() {
        // 3000 units a second, ticks at twice the server's time: 1500 a second by the ticks.
        var window = new MoveWindow();
        int found = 0;
        for (int i = 0; i <= 100; i++) {
            found += window.Add(i * 200, new Vector3(i * 300, 0, 0), i * 100L) != null ? 1 : 0;
        }
        Assert.That(found, Is.EqualTo(0), "by the ticks alone");

        window = new MoveWindow();
        var lag = new LagBudget();
        for (int i = 0; i <= 100; i++) {
            found += window.Add(i * 200, new Vector3(i * 300, 0, 0), i * 100L, lag) != null ? 1 : 0;
        }
        Assert.That(found, Is.GreaterThanOrEqualTo(8), "found about once a second once the budget is gone");
        Assert.That(lag.Level(10_000), Is.LessThan(600), "drawn again as it refills");

        // The same with the clock found fast: nothing is drawn.
        window = new MoveWindow();
        lag = new LagBudget();
        found = 0;
        for (int i = 0; i <= 100; i++) {
            found += window.Add(i * 200, new Vector3(i * 300, 0, 0), i * 100L, lag, clockFast: true) != null ? 1 : 0;
        }
        Assert.That(found, Is.GreaterThanOrEqualTo(9));
        Assert.That(lag.Level(10_000), Is.EqualTo(2000));
    }

    [Test]
    public void MoveWindowTakesPositionsHeldUpTogether() {
        // Running at 1500 a second, a position every 100 ms; 3 s of them are held up and arrive at once.
        var window = new MoveWindow();
        var lag = new LagBudget();
        for (int t = 0; t <= 20_000; t += 100) {
            bool held = t >= 5000 && t < 8000;
            Assert.That(window.Add(t, new Vector3(t * 1.5f, 0, 0), held ? 8000 : t, lag), Is.Null, $"at {t}");
        }
        Assert.That(lag.Level(8100), Is.InRange(1000, 1200), "one draw of the window's length for the burst");
    }

    // A cast the line held up is timed by the attack speed and the cuts of when it was sent, so what a player lost
    // is kept for that long too.
    [Test]
    public void RecentHighest_IsKeptForACastTheLineHeldUp() {
        var speed = new RecentHighest();
        speed.Set(150, 0);
        speed.Set(100, 10_000);
        speed.Set(100, 13_000);
        Assert.That(speed.Highest(13_000), Is.EqualTo(100));
        Assert.That(speed.Highest(10_500), Is.EqualTo(150), "sent then, arrived at 13 s");
    }
}
