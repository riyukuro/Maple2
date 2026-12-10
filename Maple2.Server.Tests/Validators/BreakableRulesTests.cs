using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Tests.Validators;

public class BreakableRulesTests {
    // Breakable 0x0027: entity id, i64 skill uid, i32 skill id, i16 level, u8 motion point, u8 attack point.
    [Test]
    public void HitPacketLayout() {
        var writer = new ByteWriter();
        writer.WriteString("abc");
        writer.WriteLong(11);
        writer.WriteInt(10000001);
        writer.WriteShort(1);
        writer.WriteByte(0);
        writer.WriteByte(2);
        var packet = new ByteReader(writer.ToArray(), 0);
        Assert.That(packet.ReadString(), Is.EqualTo("abc"));
        Assert.That(packet.ReadLong(), Is.EqualTo(11));
        Assert.That(packet.ReadInt(), Is.EqualTo(10000001));
        Assert.That(packet.ReadShort(), Is.EqualTo(1));
        Assert.That(packet.ReadByte(), Is.EqualTo(0));
        Assert.That(packet.ReadByte(), Is.EqualTo(2));
        Assert.That(packet.Available, Is.EqualTo(0));
    }

    [TestCase(BreakableState.Show, true)]
    [TestCase(BreakableState.Break, false)] // a second hit packet on a broken one
    [TestCase(BreakableState.Hide, true)]
    [TestCase(BreakableState.Unknown5, true)]
    public void OnlyABrokenBreakableIsRefused(BreakableState state, bool expected) {
        Assert.That(BreakableRules.CanBreak(state), Is.EqualTo(expected));
    }

    // A breakable built invisible has the Hide state; SetVisibleBreakableObject(ids, true) shows it, and it breaks.
    [Test]
    public void BoxShownByATriggerBreaks() {
        var actor = new BreakableActor(Visible: false, Id: 5, HideTime: 0, ResetTime: 0, GlobalDropBoxId: 0, Position: default, Rotation: default);
        var breakable = new FieldBreakable(null!, 1, "abc", actor);
        Assert.That(breakable.State, Is.EqualTo(BreakableState.Hide));

        Assert.That(breakable.SetVisible(true), Is.True);

        Assert.That(breakable.State, Is.EqualTo(BreakableState.Show));
        Assert.That(BreakableRules.CanBreak(breakable.State), Is.True);
    }

    // The mirror case: one built shown and hidden by the trigger still takes a hit.
    [Test]
    public void BoxBuiltShownBreaks() {
        var actor = new BreakableActor(Visible: true, Id: 5, HideTime: 0, ResetTime: 0, GlobalDropBoxId: 0, Position: default, Rotation: default);
        var breakable = new FieldBreakable(null!, 1, "abc", actor);
        breakable.SetVisible(false);
        Assert.That(BreakableRules.CanBreak(breakable.State), Is.True);
    }

    // 02000312_bf, the four lift platforms (moveDuration 3, moveStopDurationS 1, moveStopDurationE 5, moveRoundType 1):
    // the cycle ends at the end wait, 9000 ms; one without moveDuration does not move.
    [Test]
    public void Cycle_Length() {
        Assert.Multiple(() => {
            Assert.That(BreakableCycle.Length(3, 1, 5, 1), Is.EqualTo(9000));
            Assert.That(BreakableCycle.Length(3, 1, 5, 0), Is.EqualTo(12000));
            Assert.That(BreakableCycle.Length(0, 1, 5, 0), Is.EqualTo(0));
        });
    }

    // 52100011_qd's platforms wait 6000000 s at their end; the client sums the ms as 32-bit ints (each one truncated),
    // so the cycle wraps to 1705036704 ms. The stop points GMS2 sent on that field fit this cycle, not the unwrapped one.
    [Test]
    public void Cycle_LengthWrapsAsTheClientSumsIt() {
        Assert.Multiple(() => {
            Assert.That(BreakableCycle.Length(2, 0, 6000000, 0), Is.EqualTo(1705036704u));
            Assert.That(BreakableCycle.Ms(0.1f), Is.EqualTo(100));
            Assert.That(BreakableCycle.Ms(2.9999f), Is.EqualTo(2999));
        });
    }

    // GMS2 retail, 02000312: the lever pulls came at TimeSync ticks 122110367, 122148869 and 122163664 (to about 50 ms)
    // with added times 1713, 8089 and 2404; each puts the clock within the packet's travel time of a multiple of the
    // 9000 ms cycle, so the platform starts its cycle at the pull. Start gives the exact multiple.
    [TestCase(122110367, 1713)]
    [TestCase(122148869, 8089)]
    [TestCase(122163664, 2404)]
    public void Cycle_StartBeginsTheCycle(int tick, int retailAdded) {
        // Stopped earlier: the stop point is behind the clock, so the platform is at its base.
        int stop = tick - 5000;
        int added = BreakableCycle.Start(tick, 0, 0, stop, 9000);
        Assert.Multiple(() => {
            Assert.That((uint) BreakableCycle.Clock(tick, 0, added) % 9000, Is.EqualTo(0));
            Assert.That(added, Is.InRange(0, 8999));
            Assert.That(added, Is.EqualTo(retailAdded).Within(100));
            // Without a cycle the clock is the entity's offset.
            Assert.That(BreakableCycle.Clock(tick, 2500, BreakableCycle.Start(tick, 2500, 0, stop, 0)), Is.EqualTo(2500));
        });
    }

    // The client adds the entity's moveTimeOffset to every clock (breakableobject.cpp:382), so a start keeps the stagger
    // the map gives its platforms: 52000011_qd's platforms with offsets 0, 500 and 1000 ms on a 2000 ms cycle (stopped
    // and started again by its trigger) start 500 ms apart, as they ran before the stop. Chosen here: no
    // retail start of a platform with an offset is known.
    [TestCase(122110367)]
    [TestCase(122163664)]
    public void Cycle_StartKeepsTheOffsetStagger(int tick) {
        int stop = tick - 5000;
        Assert.Multiple(() => {
            foreach (int offset in new[] { 0, 500, 1000 }) {
                int added = BreakableCycle.Start(tick, offset, 0, stop, 2000);
                Assert.That((uint) BreakableCycle.Clock(tick, offset, added) % 2000, Is.EqualTo((uint) offset));
                // The same added time for each: only the offset sets the platform's place in the cycle.
                Assert.That(added, Is.EqualTo(BreakableCycle.Start(tick, 0, 0, stop, 2000)));
            }
        });
    }

    // A start before the platform got back to its base keeps the added time, so the round it is on goes on: GMS2
    // on 52000068_qd (25000 ms cycle) sent a start 3 ms after a stop with the same added time.
    [Test]
    public void Cycle_StartBeforeTheStopPointKeepsTheRound() {
        int stop = BreakableCycle.Stop(BreakableCycle.Clock(10000, 0, 1234), 25000, 0);
        Assert.Multiple(() => {
            Assert.That(stop, Is.EqualTo(25000));
            Assert.That(BreakableCycle.Start(10003, 0, 1234, stop, 25000), Is.EqualTo(1234));
            // At the stop point it is still on its way (the client parks it once the clock is past it).
            Assert.That(BreakableCycle.Start(25000 - 1234, 0, 1234, stop, 25000), Is.EqualTo(1234));
            // Past it: the cycle begins again.
            int added = BreakableCycle.Start(30000, 0, 1234, stop, 25000);
            Assert.That((uint) BreakableCycle.Clock(30000, 0, added) % 25000, Is.EqualTo(0));
        });
    }

    // GMS2 retail, 02000312: the stops came at ticks 122117490, 122156122 and 122170894 with the added times above;
    // the stop points sent were 122122000, 122167000 and 122176000: the next clock at the end of the 1000 ms start wait.
    [TestCase(122117490, 1713, 122122000)]
    [TestCase(122156122, 8089, 122167000)]
    [TestCase(122170894, 2404, 122176000)]
    public void Cycle_StopEndsTheRound(int tick, int added, int retailStop) {
        Assert.That(BreakableCycle.Stop(BreakableCycle.Clock(tick, 0, added), 9000, 1000), Is.EqualTo(retailStop));
    }

    // Chosen here: no retail stop inside the start wait is known; it holds at the end of that wait, in this cycle.
    [Test]
    public void Cycle_StopInTheStartWaitHoldsAtTheBase() {
        Assert.Multiple(() => {
            // Still in its start wait: it holds at the end of it, in this cycle.
            Assert.That(BreakableCycle.Stop(90500, 9000, 1000), Is.EqualTo(91000));
            Assert.That(BreakableCycle.Stop(90000, 9000, 1000), Is.EqualTo(91000));
            // Without a cycle it holds where it is.
            Assert.That(BreakableCycle.Stop(90500, 0, 0), Is.EqualTo(90500));
            // The tick wraps as the client's unsigned clock does.
            Assert.That(BreakableCycle.Clock(int.MaxValue, 1, 0), Is.EqualTo(int.MinValue));
        });
    }
}
