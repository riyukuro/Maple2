using System.Collections.Generic;
using System.Linq;
using Maple2.Server.Core.Network;

namespace Maple2.Server.Tests.Core;

public class ResumeWindowTests {
    private static byte[] Packet(byte id, int length = 10) {
        var packet = new byte[length];
        packet[0] = id;
        return packet;
    }

    private static byte[] Ids(IEnumerable<byte[]>? packets) => packets!.Select(packet => packet[0]).ToArray();

    private static bool None(byte[] _) => false;

    [Test]
    public void ReplaySendsOnlyWhatTheClientMissesAfterTheResult() {
        var window = new ResumeWindow(1000);
        for (byte i = 1; i <= 5; i++) window.Add(Packet(i));
        window.BeginHold();
        window.Add(Packet(6));

        Assert.That(Ids(window.Replay(3, Packet(100), None)), Is.EqualTo(new byte[] { 100, 4, 5, 6 }));
        Assert.That((window.First, window.Last, window.Held), Is.EqualTo((4, 7, false)));
    }

    [Test]
    public void SecondLossDuringTheReplayStaysExact() {
        var window = new ResumeWindow(1000);
        for (byte i = 1; i <= 5; i++) window.Add(Packet(i));
        window.BeginHold();
        window.Replay(3, Packet(100), None);
        // The client got the result (4) and packet 4 (5), then lost the connection again.
        window.BeginHold();
        window.Add(Packet(6));

        Assert.That(Ids(window.Replay(5, Packet(101), None)), Is.EqualTo(new byte[] { 101, 5, 6 }));
    }

    // Many sessions that keep a lot: past the total each keeps its share, so the ones that confirm lose nothing.
    [Test]
    public void OverTheTotalOfAllSessions_EachKeepsItsShare() {
        var budget = new ResumeBudget(200, 20);
        var small = new ResumeWindow(1000, budget);
        var large = new ResumeWindow(1000, budget);
        var held = new ResumeWindow(1000, budget);
        small.Add(Packet(1));
        held.BeginHold();
        for (int i = 0; i < 5; i++) Assert.That(held.Add(Packet(1)), Is.True);
        for (int i = 0; i < 14; i++) large.Add(Packet(1));
        Assert.That(budget.Bytes, Is.EqualTo(200));

        Assert.Multiple(() => {
            Assert.That(held.Add(Packet(1)), Is.False, "a hold over its share ends");
            Assert.That(small.Add(Packet(2)), Is.True);
            Assert.That(small.Bytes, Is.EqualTo(20), "one that keeps little keeps all of it");
            large.Add(Packet(1));
            Assert.That(large.Bytes, Is.EqualTo(20), "one that is far behind makes room");
        });

        held.Release();
        large.Release();
        Assert.That(budget.Bytes, Is.EqualTo(small.Bytes));
        large.Add(Packet(1));
        large.Release();
        small.Ack(small.Last);
        Assert.That(budget.Bytes, Is.Zero, "a session that is over counts for nothing, whatever is still sent to it");
        Assert.That(large.Replay(large.Last, Packet(100), None), Is.Null);
    }

    [Test]
    public void AckFreesAndRefusesNumbersNeverSent() {
        var window = new ResumeWindow(1000);
        for (byte i = 1; i <= 4; i++) window.Add(Packet(i));

        Assert.That(window.Ack(3), Is.True);
        Assert.That((window.First, window.Bytes), Is.EqualTo((4, 10)));
        Assert.That(window.Ack(2), Is.True, "an older confirmation frees nothing");
        Assert.That(window.Ack(5), Is.False);
        Assert.That(window.Ack(-1), Is.False);
        Assert.That((window.First, window.Bytes), Is.EqualTo((4, 10)));
    }

    [Test]
    public void ConnectedWindowStaysUnderItsCapAndRefusesAClientTooFarBehind() {
        var window = new ResumeWindow(100);
        for (int i = 1; i <= 1000; i++) {
            Assert.That(window.Add(Packet((byte) i)), Is.True);
            Assert.That(window.Bytes, Is.LessThanOrEqualTo(100));
        }
        window.BeginHold();

        Assert.That(window.Replay(989, Packet(100), None), Is.Null);
        Assert.That(window.Replay(1001, Packet(100), None), Is.Null);
        Assert.That(window.Held, Is.True, "a refused resume leaves the hold");
        Assert.That(window.Replay(990, Packet(100), None), Has.Count.EqualTo(11));
    }

    [Test]
    public void PacketLargerThanTheCapIsNotKept() {
        var window = new ResumeWindow(100);
        window.Add(Packet(1, 200));

        Assert.That((window.First, window.Last, window.Bytes), Is.EqualTo((2, 1, 0)));
    }

    [Test]
    public void HoldOverItsCapSaysSo() {
        var window = new ResumeWindow(100);
        window.BeginHold();
        for (byte i = 0; i < 10; i++) Assert.That(window.Add(Packet(i)), Is.True);

        Assert.That(window.Add(Packet(10)), Is.False);
    }

    [Test]
    public void HeldStateKeepsOnlyItsNewestAtItsNewestPlace() {
        var window = new ResumeWindow(100);
        window.BeginHold();
        for (byte i = 0; i < 200; i++) {
            Assert.That(window.Add(Packet(i), 7), Is.True);
        }
        window.Add(Packet(201));
        window.Add(Packet(202), 7);
        window.Add(Packet(203), 8);

        Assert.That(window.Bytes, Is.EqualTo(30));
        Assert.That(Ids(window.Replay(0, Packet(100), None)), Is.EqualTo(new byte[] { 100, 201, 202, 203 }));
    }

    // A long hold beside many who move: the places of the replaced states are given up, and the order stays.
    [Test]
    public void ManyReplacedStates_LeaveNothingBehind() {
        var window = new ResumeWindow(100_000);
        window.BeginHold();
        window.Add(Packet(200));
        for (int round = 0; round < 1000; round++) {
            for (byte id = 1; id <= 20; id++) {
                window.Add(Packet(id), id);
            }
            if (round == 500) window.Add(Packet(201));
        }

        var waiting = (System.Collections.ICollection) typeof(ResumeWindow)
            .GetField("waiting", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window)!;
        Assert.That(waiting.Count, Is.LessThan(2200));
        Assert.That(window.Bytes, Is.EqualTo(22 * 10));
        Assert.That(Ids(window.Replay(0, Packet(100), None)),
            Is.EqualTo(new byte[] { 100, 200, 201 }.Concat(Enumerable.Range(1, 20).Select(id => (byte) id))));
    }

    [Test]
    public void SkippedPacketsTakeNoNumber() {
        var window = new ResumeWindow(1000);
        for (byte i = 1; i <= 4; i++) window.Add(Packet(i));
        window.BeginHold();

        Assert.That(Ids(window.Replay(1, Packet(100), packet => packet[0] == 3)), Is.EqualTo(new byte[] { 100, 2, 4 }));
        Assert.That(window.Last, Is.EqualTo(4));
    }
}
