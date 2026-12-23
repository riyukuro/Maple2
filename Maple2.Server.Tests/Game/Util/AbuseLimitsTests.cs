using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.Util;

// The rate limits on chat lines, whispers and trade requests, the cooldown-only cast mode and the move checks'
// bounds.
public class AbuseLimitsTests {
    [Test]
    public void BucketTakesTheBurstThenOneEachRefill() {
        var bucket = new TokenBucket(3, 1000);
        for (int i = 0; i < 3; i++) {
            Assert.That(bucket.TryTake(0, out _), Is.True, $"use {i}");
        }
        Assert.That(bucket.TryTake(0, out long wait), Is.False);
        Assert.That(wait, Is.EqualTo(1000));
        Assert.That(bucket.TryTake(400, out wait), Is.False);
        Assert.That(wait, Is.EqualTo(600), "the time to the next whole use");
        Assert.That(bucket.TryTake(1000, out _), Is.True);
        Assert.That(bucket.TryTake(1000, out _), Is.False);
        // A long rest gives back the burst, never more.
        for (int i = 0; i < 3; i++) {
            Assert.That(bucket.TryTake(60_000, out _), Is.True, $"after a rest, use {i}");
        }
        Assert.That(bucket.TryTake(60_000, out _), Is.False);
    }

    [Test]
    public void BucketAtTheSteadyRateIsNeverRefused() {
        var bucket = new TokenBucket(1, 1000);
        for (long now = 0; now < 100_000; now += 1000) {
            Assert.That(bucket.TryTake(now, out _), Is.True, $"at {now}");
        }
    }

    [Test]
    public void BucketDoesNotRefillOnAClockThatGoesBack() {
        var bucket = new TokenBucket(1, 1000);
        Assert.That(bucket.TryTake(5000, out _), Is.True);
        Assert.That(bucket.TryTake(4000, out _), Is.False);
        Assert.That(bucket.TryTake(5999, out _), Is.False);
        Assert.That(bucket.TryTake(6000, out _), Is.True);
    }

    [TestCase(0, 1000)]
    [TestCase(5, 0)]
    [TestCase(-1, 1000)]
    public void BucketOfNoBurstOrRefillIsOff(int burst, long refillMs) {
        var bucket = new TokenBucket(burst, refillMs);
        Assert.That(bucket.Off, Is.True);
        for (int i = 0; i < 1000; i++) {
            Assert.That(bucket.TryTake(0, out long wait), Is.True);
            Assert.That(wait, Is.Zero);
        }
    }

    [Test]
    public void SettingKeepsTheDefaultForAnythingButAWholeNumber() {
        Assert.That(AbuseLimitSetting.Parse(null, 10), Is.EqualTo(10));
        Assert.That(AbuseLimitSetting.Parse("", 10), Is.EqualTo(10));
        Assert.That(AbuseLimitSetting.Parse("x", 10), Is.EqualTo(10));
        Assert.That(AbuseLimitSetting.Parse("-3", 10), Is.EqualTo(10));
        Assert.That(AbuseLimitSetting.Parse("2.5", 10), Is.EqualTo(10));
        Assert.That(AbuseLimitSetting.Parse(" 0 ", 10), Is.EqualTo(0));
        Assert.That(AbuseLimitSetting.Parse("25", 10), Is.EqualTo(25));
        Assert.That(AbuseLimitSetting.Parse("5000", 1000L), Is.EqualTo(5000L));
        Assert.That(AbuseLimitSetting.Parse("-1", 1000L), Is.EqualTo(1000L));
    }

    [Test]
    public void DefaultsAreAboveHandTyping() {
        // Unset in the test run: the defaults.
        Assert.That(AbuseLimitSetting.Chat, Is.EqualTo((AbuseLimitSetting.DefaultChatBurst, AbuseLimitSetting.DefaultChatRefillMs)));
        Assert.That(AbuseLimitSetting.Whisper, Is.EqualTo((AbuseLimitSetting.DefaultWhisperBurst, AbuseLimitSetting.DefaultWhisperRefillMs)));
        Assert.That(AbuseLimitSetting.Trade, Is.EqualTo((AbuseLimitSetting.DefaultTradeBurst, AbuseLimitSetting.DefaultTradeRefillMs)));
        Assert.That(AbuseLimitSetting.HomeVisit, Is.EqualTo((AbuseLimitSetting.DefaultHomeVisitBurst, AbuseLimitSetting.DefaultHomeVisitRefillMs)));
        Assert.That(AbuseLimitSetting.HomePassword, Is.EqualTo((AbuseLimitSetting.DefaultHomePasswordBurst, AbuseLimitSetting.DefaultHomePasswordRefillMs)));
        Assert.That(AbuseLimitSetting.HomeLoad, Is.EqualTo((AbuseLimitSetting.DefaultHomeLoadBurst, AbuseLimitSetting.DefaultHomeLoadRefillMs)));
    }

    [Test]
    public void EachTypedLineTakesItsBucket() {
        var limits = new CharacterLimits();
        Assert.That(limits.For(ChatType.WhisperTo), Is.SameAs(limits.Whispers));
        foreach (ChatType type in new[] { ChatType.Normal, ChatType.Party, ChatType.Guild, ChatType.GuildNotice, ChatType.World,
                     ChatType.Channel, ChatType.Super, ChatType.Club, ChatType.Wedding, ChatType.UgcEvent }) {
            Assert.That(limits.For(type), Is.SameAs(limits.ChatLines), type.ToString());
        }
        // Lines the client builds itself.
        Assert.That(limits.For(ChatType.WhisperReject), Is.Null);
        Assert.That(limits.For(ChatType.WhisperFrom), Is.Null);
    }

    [Test]
    public void GmIsExempt() {
        Assert.That(CharacterLimits.Exempt(AdminPermissions.None), Is.False);
        Assert.That(CharacterLimits.Exempt(AdminPermissions.GameMaster), Is.True);
        Assert.That(CharacterLimits.Exempt(AdminPermissions.Admin), Is.True);
    }

    // MS2_ABUSE_GM_EXEMPT=off checks a GM as a player (a live test with GM accounts); anything else keeps the exemption.
    [Test]
    public void GmExemptionTurnsOffOnlyWhenNamed() {
        Assert.That(AbuseLimitSetting.ParseGmExempt(null), Is.True);
        Assert.That(AbuseLimitSetting.ParseGmExempt(""), Is.True);
        Assert.That(AbuseLimitSetting.ParseGmExempt("on"), Is.True);
        Assert.That(AbuseLimitSetting.ParseGmExempt("no"), Is.True);
        Assert.That(AbuseLimitSetting.ParseGmExempt(" OFF "), Is.False);
        Assert.That(CharacterLimits.Exempt(AdminPermissions.GameMaster, gmExempt: false), Is.False);
        Assert.That(CharacterLimits.Exempt(AdminPermissions.GameMaster, gmExempt: true), Is.True);
        Assert.That(CharacterLimits.Exempt(AdminPermissions.None, gmExempt: true), Is.False);
    }

    [Test]
    public void LimitsStayWithTheCharacterAcrossSessions() {
        const long id = 9_100_000_001;
        // The prune time is shared by every session of the test run (a session asks for its limits at the real tick
        // count), so the times here start at the real tick count: a time near 0 would sit before a prune another test
        // had set and never run it.
        long start = System.Environment.TickCount64;
        CharacterLimits first = CharacterLimits.Of(id, start);
        Assert.That(CharacterLimits.Of(id, start + 500), Is.SameAs(first), "a relog finds the same buckets");
        Assert.That(CharacterLimits.Of(id + 1, start + 500), Is.Not.SameAs(first));
        // Pruned once nothing asked for it in ForgetAfterMs (the prune runs at most once in that time).
        long later = start + 500 + 2 * CharacterLimits.ForgetAfterMs + 1;
        CharacterLimits.Of(id + 2, later);
        Assert.That(CharacterLimits.Of(id, later + 1), Is.Not.SameAs(first));
    }

    [Test]
    public void CooldownModeRefusesOnlyCooldownAndRecharge() {
        Assert.That(CastCheckSetting.Parse("cooldown"), Is.EqualTo(CastCheckMode.Cooldown));
        Assert.That(CastCheckSetting.Parse(" Cooldown "), Is.EqualTo(CastCheckMode.Cooldown));
        Assert.That(CastCheckSetting.Parse("enforce"), Is.EqualTo(CastCheckMode.Enforce));
        Assert.That(CastCheckSetting.Parse("cool"), Is.EqualTo(CastCheckSetting.Default));
        Assert.That(CastCheckSetting.Parse(null), Is.EqualTo(CastCheckMode.Enforce));

        const string cooldown = "cooldown 3000 ms, 1200 ms since the last cast";
        const string recharge = "recharge, no use ready";
        const string motion = "motion 500 ms, 300 ms since the last cast";
        Assert.That(CastCheckSetting.RefusesCast(CastCheckMode.LogOnly, cooldown), Is.False);
        Assert.That(CastCheckSetting.RefusesCast(CastCheckMode.Cooldown, cooldown), Is.True);
        Assert.That(CastCheckSetting.RefusesCast(CastCheckMode.Cooldown, recharge), Is.True);
        Assert.That(CastCheckSetting.RefusesCast(CastCheckMode.Cooldown, motion), Is.False);
        Assert.That(CastCheckSetting.RefusesCast(CastCheckMode.Enforce, motion), Is.True);
    }

    [Test]
    public void MoveSettingRefusesUnlessSetToLog() {
        Assert.That(MoveCheckSetting.Parse(null), Is.EqualTo(MoveCheckMode.Enforce));
        Assert.That(MoveCheckSetting.Parse(" Log "), Is.EqualTo(MoveCheckMode.LogOnly));
        Assert.That(MoveCheckSetting.Parse("off"), Is.EqualTo(MoveCheckMode.LogOnly));
        Assert.That(MoveCheckSetting.Parse(" Enforce "), Is.EqualTo(MoveCheckMode.Enforce));
        Assert.That(MoveCheckSetting.Mode, Is.EqualTo(MoveCheckMode.Enforce), "unset: refuses");
    }

    [Test]
    public void FootBoundGrowsWithTheSpeedStatUpToTheClientsCap() {
        Assert.That(MoveRules.FootMaxDistance(100), Is.EqualTo(MoveRules.MaxDistance));
        Assert.That(MoveRules.FootMaxDistance(30), Is.EqualTo(MoveRules.MaxDistance), "never below the base bound");
        Assert.That(MoveRules.FootMaxDistance(150), Is.EqualTo(MoveRules.MaxDistance * 1.5f).Within(0.01f));
        Assert.That(MoveRules.FootMaxDistance(400), Is.EqualTo(MoveRules.MaxDistance * 1.7f).Within(0.01f), "CalcMsiR clips at 1.7");
        Assert.That(MoveRules.FootMaxDistance(double.NaN), Is.EqualTo(MoveRules.MaxDistance));
    }

    [Test]
    public void QuietBoundIsTheLongerOfArrivalsAndTicks() {
        Assert.That(MoveRules.QuietMaxDistance(1800, 500, 400, clockFast: false), Is.EqualTo(1800f), "never below one window");
        Assert.That(MoveRules.QuietMaxDistance(1800, 3000, 1000, clockFast: false), Is.EqualTo(5400f));
        Assert.That(MoveRules.QuietMaxDistance(1800, 1000, 4000, clockFast: false), Is.EqualTo(7200f), "held up on the link");
        Assert.That(MoveRules.QuietMaxDistance(1800, 1000, 4000, clockFast: true), Is.EqualTo(1800f), "fast ticks do not count");
    }

    // A position every 100 ms walking at 350 a second, then none for gap ms, then one at the given place.
    private static Vector3? AfterQuiet(MoveWindow window, long gap, Vector3 next, float maxDistance = MoveRules.MaxDistance) {
        for (int t = 0; t <= 2000; t += 100) {
            Assert.That(window.Add(t, new Vector3(t * 0.35f, 0, 0), t, maxDistance: maxDistance), Is.Null, $"walk at {t}");
        }
        return window.Add((int) (2000 + gap), next, 2000 + gap, maxDistance: maxDistance);
    }

    [Test]
    public void JumpAfterAQuietTimeIsFound() {
        var window = new MoveWindow();
        Assert.That(AfterQuiet(window, 1500, new Vector3(700 + 5000, 0, 0)), Is.EqualTo(new Vector3(700, 0, 0)));
        Assert.That(window.Fast, Is.EqualTo(1));
    }

    [Test]
    public void WalkAfterAQuietTimeIsTaken() {
        // Standing still for 1.5 s, then on: within one window of the last place.
        Assert.That(AfterQuiet(new MoveWindow(), 1500, new Vector3(700 + 500, 0, 0)), Is.Null);
        // A long quiet time (a held-up link) takes the distance of that time.
        Assert.That(AfterQuiet(new MoveWindow(), 10_000, new Vector3(700 + 10_000, 0, 0)), Is.Null);
        // Straight down (a fall) is not counted.
        Assert.That(AfterQuiet(new MoveWindow(), 1500, new Vector3(700, 0, -20_000)), Is.Null);
    }

    [Test]
    public void ServerMoveClearsTheQuietPlace() {
        var window = new MoveWindow();
        for (int t = 0; t <= 2000; t += 100) {
            window.Add(t, new Vector3(t * 0.35f, 0, 0), t);
        }
        // A portal, a revive or a GM move: the next position is far off and is taken.
        window.ServerMoved(2100);
        Assert.That(window.Add(4500, new Vector3(50_000, 0, 0), 4500), Is.Null);
        Assert.That(window.Fast, Is.Zero);
    }

    [Test]
    public void SpeedBuffBoundTakesTheFasterRun() {
        // Movement speed 170: 595 a second, 1.7 times the walk; a dash of 1500 within one window on top.
        float bound = MoveRules.FootMaxDistance(170);
        var window = new MoveWindow();
        float x = 0;
        for (int t = 0; t <= 10_000; t += 100) {
            x += t == 5000 ? 1500 : 59.5f;
            Assert.That(window.Add(t, new Vector3(x, 0, 0), t, maxDistance: bound), Is.Null, $"at {t}");
        }
        // The same run at the base bound is found.
        window = new MoveWindow();
        x = 0;
        int found = 0;
        for (int t = 0; t <= 10_000; t += 100) {
            x += t == 5000 ? 1500 : 59.5f;
            found += window.Add(t, new Vector3(x, 0, 0), t) != null ? 1 : 0;
        }
        Assert.That(found, Is.GreaterThan(0));
    }

    // Enforce puts the player back where the window started: the window starts again from there, with no grace,
    // so a client that goes on from the far place (it did not follow the move) is found again at once.
    [Test]
    public void PulledBackMeasuresFromThePlaceSentBack() {
        var window = new MoveWindow();
        for (int t = 0; t <= 1000; t += 100) {
            window.Add(t, new Vector3(t * 0.35f, 0, 0), t);
        }
        var back = new Vector3(0, 0, 0);
        Assert.That(window.Add(1100, new Vector3(20_000, 0, 0), 1100), Is.Not.Null);
        // The pull-back packet starts a server move's grace (PortalPacket.MoveByPortal); PulledBack ends it.
        window.ServerMoved(1100);
        window.PulledBack(back, 1100);
        Assert.That(window.Add(1200, new Vector3(20_100, 0, 0), 1200), Is.EqualTo(back), "the far place again");
        window.PulledBack(back, 1200);
        Assert.That(window.Add(1300, new Vector3(50, 0, 0), 1300), Is.Null, "a position near the place sent back");
        Assert.That(window.Add(1400, new Vector3(85, 0, 0), 1400), Is.Null);
        Assert.That(window.Fast, Is.EqualTo(2));
    }

    // The pull-back packet is sent at most once in MoveRules.PullBackEveryMs.
    [Test]
    public void PullBackIsSentAtMostOnceInItsTime() {
        var window = new MoveWindow();
        Assert.That(window.PullBackDue(10_000), Is.True);
        Assert.That(window.PullBackDue(10_100), Is.False);
        Assert.That(window.PullBackDue(10_000 + MoveRules.PullBackEveryMs - 1), Is.False);
        Assert.That(window.PullBackDue(10_000 + MoveRules.PullBackEveryMs), Is.True);
        Assert.That(new MoveWindow().PullBackDue(long.MinValue + 1), Is.True, "the first one is always sent");
    }

    // A refill time of 0, like a burst of 0, turns a limit off.
    [Test]
    public void ZeroRefillTurnsTheLimitOff() {
        var bucket = new TokenBucket(3, 0);
        Assert.That(bucket.Off, Is.True);
        for (int i = 0; i < 100; i++) {
            Assert.That(bucket.TryTake(0, out _), Is.True, $"use {i}");
        }
    }

    // A use (a line, a whisper, a trade request) moves the time the entry is kept from, as a map entry does.
    [Test]
    public void UseMovesTheKeptTime() {
        var limits = new CharacterLimits();
        limits.Used(5_000);
        Assert.That(limits.LastUsed, Is.EqualTo(5_000));
        limits.Used(9_000);
        Assert.That(limits.LastUsed, Is.EqualTo(9_000));
    }
}
