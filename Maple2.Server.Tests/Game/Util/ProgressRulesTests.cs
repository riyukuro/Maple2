using System.Linq;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.Util;

public class ProgressRulesTests {
    [Test]
    public void SettingRefusesUnlessLogIsNamed() {
        Assert.That(ProgressCheckSetting.Parse(null), Is.EqualTo(ProgressCheckMode.Refuse));
        Assert.That(ProgressCheckSetting.Parse(""), Is.EqualTo(ProgressCheckMode.Refuse));
        Assert.That(ProgressCheckSetting.Parse("off"), Is.EqualTo(ProgressCheckMode.Refuse));
        Assert.That(ProgressCheckSetting.Parse(" Log "), Is.EqualTo(ProgressCheckMode.LogOnly));
    }

    // The busiest retail runs: 8 jumps in a second, 67 in a minute, all counted.
    [Test]
    public void JumpsAtTheRetailRate_AllCount() {
        GameSession session = new TestGameSession().Start();
        var checks = new ProgressChecks();
        int counted = 0;
        for (int i = 0; i < 8; i++) {
            counted += checks.TakeJump(session, 1_000_000 + i * 125) ? 1 : 0;
        }
        for (int i = 0; i < 59; i++) {
            counted += checks.TakeJump(session, 1_001_000 + i * 1000) ? 1 : 0;
        }
        Assert.That(counted, Is.EqualTo(67));
    }

    // A flood counts the burst and then the refill: 40 at once, 4 a second after them.
    [Test]
    public void AJumpFlood_CountsTheBurstAndTheRefill() {
        GameSession session = new TestGameSession().Start();
        var checks = new ProgressChecks();
        int counted = 0;
        for (int i = 0; i < 10_000; i++) {
            counted += checks.TakeJump(session, 1_000_000 + i) ? 1 : 0;
        }
        Assert.That(counted, Is.InRange(ProgressChecks.JumpBurst + 38, ProgressChecks.JumpBurst + 40));
    }

    // An emote key pressed four times a second for a minute, and the emotes a line held back for 5 s at that rate.
    [Test]
    public void EmotesAtTheRateOfAHand_AllCount() {
        GameSession session = new TestGameSession().Start();
        var checks = new ProgressChecks();
        Assert.Multiple(() => {
            Assert.That(Enumerable.Range(0, 240).Count(i => checks.TakeEmote(session, 1_000_000 + i * 250)), Is.EqualTo(240));
            Assert.That(Enumerable.Range(0, 20).Count(_ => checks.TakeEmote(session, 1_070_000)), Is.EqualTo(20));
        });
    }

    // Emotes: the four in 5 s of the retail runs count; cheers: both kinds of the concert dialog, each held for 2 s by
    // the client, count for ten minutes.
    [Test]
    public void EmotesAndCheersAtTheClientsRate_AllCount() {
        GameSession session = new TestGameSession().Start();
        var checks = new ProgressChecks();
        Assert.Multiple(() => {
            for (int i = 0; i < 4; i++) {
                Assert.That(checks.TakeEmote(session, 1_000_000 + i * 1100), Is.True);
            }
            for (int i = 0; i < 300; i++) {
                Assert.That(checks.TakeCheer(session, 1_000_000 + i * 2000), Is.True);
                Assert.That(checks.TakeCheer(session, 1_000_000 + i * 2000), Is.True);
            }
        });
    }

    [Test]
    public void EachKindHasItsOwnBudget() {
        GameSession session = new TestGameSession().Start();
        var checks = new ProgressChecks();
        for (int i = 0; i < 100; i++) {
            checks.TakeCheer(session, 1_000_000);
        }
        Assert.Multiple(() => {
            Assert.That(checks.TakeCheer(session, 1_000_000), Is.False);
            Assert.That(checks.TakeEmote(session, 1_000_000), Is.True);
            Assert.That(checks.TakeJump(session, 1_000_000), Is.True);
        });
    }

    // A flood of refused requests makes one line's text, in both modes.
    [TestCase(ProgressCheckMode.Refuse)]
    [TestCase(ProgressCheckMode.LogOnly)]
    public void AReason_IsMadeOnlyForALine(ProgressCheckMode set) {
        GameSession session = new TestGameSession().Start();
        var checks = new ProgressChecks();
        int made = 0;
        string Part() => $"part {++made}";
        ProgressCheckMode mode = ProgressCheckSetting.Mode;
        ProgressCheckSetting.Mode = set;
        try {
            for (int i = 0; i < 100; i++) {
                Assert.That(checks.Refuses(session, ProgressCheck.TalkReach, $"reason {Part()}"), Is.EqualTo(set == ProgressCheckMode.Refuse));
            }
        } finally {
            ProgressCheckSetting.Mode = mode;
        }
        Assert.That(made, Is.EqualTo(1));
    }

    [Test]
    public void LogOnly_CountsEverything() {
        GameSession session = new TestGameSession().Start();
        var checks = new ProgressChecks();
        ProgressCheckMode mode = ProgressCheckSetting.Mode;
        ProgressCheckSetting.Mode = ProgressCheckMode.LogOnly;
        try {
            Assert.That(Enumerable.Range(0, 100).All(_ => checks.TakeEmote(session, 1_000_000)), Is.True);
        } finally {
            ProgressCheckSetting.Mode = mode;
        }
    }
}
