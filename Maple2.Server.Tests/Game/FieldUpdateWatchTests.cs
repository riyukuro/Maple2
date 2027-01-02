using System.Threading;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// SLOW_FIELD_UPDATE_MS: the log line about a field's update that took long.
public class FieldUpdateWatchTests {
    private int limit;

    [SetUp]
    public void SetUp() => limit = FieldUpdateWatch.LimitMs;

    [TearDown]
    public void TearDown() => FieldUpdateWatch.LimitMs = limit;

    [TestCase(null, 0)]
    [TestCase("", 0)]
    [TestCase("0", 0)]
    [TestCase("-5", 0)]
    [TestCase("often", 0)]
    [TestCase("100", 100)]
    public void Setting(string? value, int ms) => Assert.That(FieldUpdateWatch.Parse(value), Is.EqualTo(ms));

    [Test]
    public void Off_MeasuresNothing() {
        FieldUpdateWatch.LimitMs = 0;
        Assert.That(FieldUpdateWatch.Create(), Is.Null);
    }

    [Test]
    public void NamesWhatTookLong() {
        FieldUpdateWatch.LimitMs = 30;
        FieldUpdateWatch watch = FieldUpdateWatch.Create()!;
        watch.Begin();
        watch.Mark("packets");
        Thread.Sleep(40);
        watch.Mark("MailHandler");
        watch.Mark("MailHandler");
        watch.Mark("npcs");

        string? line = watch.End();

        Assert.That(line, Does.Match(@"^\d+ ms: MailHandler \d+ ms \(2x, longest \d+\), "));
        Assert.That(line, Does.Contain("garbage collector"));
    }

    // The steps of the update before are not in the next one's line.
    [Test]
    public void EachUpdate_CountsItsOwn() {
        FieldUpdateWatch.LimitMs = 30;
        FieldUpdateWatch watch = FieldUpdateWatch.Create()!;
        watch.Begin();
        Thread.Sleep(40);
        watch.Mark("players");
        Assert.That(watch.End(), Does.Contain("players"));

        watch.Begin();
        Thread.Sleep(40);
        watch.Mark("npcs");

        Assert.That(watch.End(), Does.Contain("npcs").And.Not.Contain("players").And.Contain("after the one before"));
    }

    [Test]
    public void AShortUpdate_IsNotNamed() {
        FieldUpdateWatch.LimitMs = 10000;
        FieldUpdateWatch watch = FieldUpdateWatch.Create()!;
        watch.Begin();
        watch.Mark("npcs");

        Assert.That(watch.End(), Is.Null);
    }
}
