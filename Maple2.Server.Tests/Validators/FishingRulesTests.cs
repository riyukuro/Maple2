using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using Maple2.File.IO;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;

namespace Maple2.Server.Tests.Validators;

public class FishingRulesTests {
    // The bar's time is the fishing time less the rod's cut (KR rods take off 0 to 7000).
    [TestCase(0, 15000)]
    [TestCase(3000, 12000)]
    [TestCase(7000, 8000)]
    [TestCase(-1, 15000)]
    [TestCase(20000, 1)]
    public void BarIsTheFishingTimeLessTheRodsCut(int cut, int expected) {
        Assert.That(FishingRules.BarTicks(cut), Is.EqualTo(expected));
    }

    // Every fish of the data pack has the one fishing time the bar uses (KR 233 rows). Skips without the pack.
    [Test]
    public void EveryFishHasTheFishingTimeOfTheBar() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Server.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Server.m2d");
        }
        using var reader = new M2dReader(Path.Combine(root!, "Server.m2d"));
        var times = new List<string>();
        foreach (var file in reader.Files.Where(file => Path.GetFileName(file.Name).Equals("fish.xml", StringComparison.OrdinalIgnoreCase))) {
            times.AddRange(reader.GetXmlDocument(file).SelectNodes("//*[@fishingTime]")!.OfType<XmlElement>().Select(row => row.GetAttribute("fishingTime")));
        }
        Assert.That(times, Is.Not.Empty);
        Assert.That(times.Distinct(), Is.EqualTo(new[] { FishingRules.FishingTicks.ToString() }));
    }

    // Fishing 0x0073 mode 8 after the mode byte: u8 result.
    [TestCase((byte) 1, true, 20000, 15000, true)] // bite, tick passed
    [TestCase((byte) 1, true, 14500, 15000, true)] // inside the slack
    [TestCase((byte) 1, true, 10001, 15000, false)] // sent right after the start
    [TestCase((byte) 1, false, 40000, 15000, false)] // the cast had no bite
    [TestCase((byte) 0, true, 20000, 15000, false)] // the client reports a miss
    public void ResultByteOfCatch(byte wire, bool bite, long nowTick, long biteTick, bool expected) {
        var packet = new ByteReader(new byte[] { wire }, 0);
        bool success = packet.ReadBool();
        Assert.That(packet.Available, Is.EqualTo(0));
        Assert.That(FishingRules.IsCatch(success, bite, nowTick, biteTick), Is.EqualTo(expected));
    }

    // The reel game lasts 5 s from the bite tick, with 2 s of room.
    [TestCase(15000, true)]
    [TestCase(17999, true)]
    [TestCase(18000, false)]
    [TestCase(20000, false)]
    public void ReelGameHasAShortestTime(long nowTick, bool tooShort) {
        Assert.That(FishingRules.IsFightTooShort(nowTick, 15000), Is.EqualTo(tooShort));
    }

    // Result 0 on a cast without the reel game gets no answer and keeps the cast; with the game it ends it.
    [TestCase(false, false, true)]
    [TestCase(true, false, false)]
    [TestCase(false, true, false)]
    [TestCase(true, true, false)]
    public void ResultZeroWithoutTheGameIsIgnored(bool clientSuccess, bool fightGame, bool expected) {
        Assert.That(FishingRules.IsIgnoredResult(clientSuccess, fightGame), Is.EqualTo(expected));
    }

    // A cast whose reel game was won, then the next cast: the game flag of the start answer comes from the
    // new cast only. Without a bite there is no game, so the client does not send a "great" result that
    // the server would then refuse.
    [Test]
    public void ReelGameDoesNotCarryToTheNextCast() {
        // Cast 1: bite, fight roll under the chance: game, and the won catch counts.
        Assert.That(FishingRules.IsFightGame(true, false, 100, 3000), Is.True);
        Assert.That(FishingRules.IsCatch(true, true, 20000, 15000), Is.True);
        // Cast 2: no bite, whatever the roll: no game.
        Assert.That(FishingRules.IsFightGame(false, false, 100, 3000), Is.False);
        // Cast 3: bite, roll over the chance: no game, a plain catch.
        Assert.That(FishingRules.IsFightGame(true, false, 3000, 3000), Is.False);
        Assert.That(FishingRules.IsCatch(true, true, 20000, 15000), Is.True);
        // Auto fishing never opens the game.
        Assert.That(FishingRules.IsFightGame(true, true, 100, 3000), Is.False);
    }

    // Fishing mode 10 with 0: only when the last AutoFish buff ends while the player fishes.
    [TestCase(true, false, true, true)]
    [TestCase(true, true, true, false)] // another AutoFish buff is still held
    [TestCase(true, false, false, false)] // not fishing
    [TestCase(false, false, true, false)] // no AutoFish buff ended
    public void AutoFishEndNotice(bool removed, bool still, bool fishing, bool expected) {
        Assert.That(FishingRules.AutoFishEndNotice(removed, still, fishing), Is.EqualTo(expected));
    }
}
