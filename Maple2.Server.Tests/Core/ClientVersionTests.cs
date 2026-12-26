using System;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Tools;

namespace Maple2.Server.Tests.Core;

// The CLIENT_VERSION setting and the packet numbers of the global client.
public class ClientVersionTests {
    [TestCase(null, 2525u)]
    [TestCase(" ", 2525u)]
    [TestCase("2525", 2525u)]
    [TestCase(" 12 ", 12u)]
    public void TheSettingIsRead(string? value, uint version) {
        Assert.That(ClientVersion.TryRead(value, out uint read, out string error), Is.True);
        Assert.That((read, error), Is.EqualTo((version, string.Empty)));
    }

    [TestCase("13")]
    [TestCase("-12")]
    [TestCase("GMS2")]
    public void AnotherValueIsRefused(string value) {
        Assert.That(ClientVersion.TryRead(value, out _, out string error), Is.False);
        Assert.That(error, Does.Contain(value));
    }

    [TestCase(SendOp.RequestVersion, 0x01)]
    [TestCase(SendOp.ItemInventory, 0x21)]
    [TestCase(SendOp.Stat, 0x2F)]
    [TestCase(SendOp.Buddy, 0x63)]
    [TestCase(SendOp.LimitBreak, 0x130)]
    [TestCase(SendOp.Extension, 0x7E00)]
    [TestCase(SendOp.DpsStat, WireNumbers.NONE)]
    [TestCase(SendOp.HomeBlock, WireNumbers.NONE)]
    public void SentNumbers(SendOp op, int number) {
        Assert.That(WireNumbers.ToGms2(op), Is.EqualTo(number));
    }

    // Every number the global client sends comes in as one packet of this server, and none twice.
    [Test]
    public void ReceivedNumbers() {
        var seen = new System.Collections.Generic.HashSet<RecvOp>();
        for (ushort number = 0; number < 0xC4; number++) {
            RecvOp op = WireNumbers.FromGms2(number);
            Assert.That((ushort) op == WireNumbers.NONE, Is.EqualTo(number is 0x38 or 0xAC), $"0x{number:X}");
            Assert.That((ushort) op == WireNumbers.NONE || seen.Add(op), Is.True, $"0x{number:X}");
        }
        Assert.That(WireNumbers.FromGms2(0x39), Is.EqualTo(RecvOp.Ugc));
        Assert.That(WireNumbers.FromGms2(0xAF), Is.EqualTo(RecvOp.Lapenshard));
    }

    [Test]
    public void AnotherConnectionsCopyKeepsItsNumber() {
        byte[] packet = [0x2E, 0x00, 7];
        Assert.That(WireNumbers.ForGms2(packet), Is.EqualTo(new byte[] { 0x2F, 0x00, 7 }));
        Assert.That(packet[0], Is.EqualTo(0x2E));
        Assert.That(WireNumbers.ForGms2([0x86, 0x00, 7]), Is.Null);
    }
}
