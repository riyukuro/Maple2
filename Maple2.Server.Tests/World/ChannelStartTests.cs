using System;
using System.Threading;
using Maple2.Server.Core.Helpers;
using Maple2.Server.World.Containers;

namespace Maple2.Server.Tests.World;

// Two Game servers started together: the first one's channel is pending until its Game server listens, which
// takes some seconds (it loads its data first). The World server's health check of it gets no answer meanwhile.
public class ChannelStartTests {
    [TestCase(true, 0L, true)]
    [TestCase(false, 0L, false)]
    [TestCase(false, ChannelRegisterRules.StartGraceMs - 1, false)]
    [TestCase(false, ChannelRegisterRules.StartGraceMs, true)]
    public void AnUnansweredCheckEndsOnlyAServedOrLateChannel(bool served, long pendingMs, bool expected) {
        Assert.That(ChannelRegisterRules.UnansweredCheckEndsChannel(served, pendingMs), Is.EqualTo(expected));
    }

    // The second Game server gets an id of its own, and the first one keeps its id when it checks its link.
    // The gRPC address is one nothing listens on, so the health checks of channel 1 get no answer.
    [Test]
    public void ASecondGameServerDoesNotTakeAStartingChannel() {
        var lookup = new ChannelClientLookup();
        (_, _, int first) = lookup.FindOrCreateChannelByIp("127.0.0.1", "127.0.0.2", false, "first");
        Assert.That(first, Is.EqualTo(1));

        // The monitor's first check runs at once and fails at once (connection refused).
        Thread.Sleep(1500);

        (ushort secondPort, _, int second) = lookup.FindOrCreateChannelByIp("127.0.0.1", "127.0.0.2", false, "second");
        Assert.That(second, Is.EqualTo(2));
        Assert.That(secondPort, Is.EqualTo(Maple2.Server.Core.Constants.Target.BaseGamePort + 2));

        (_, _, int again, bool known) = lookup.Register("127.0.0.1", "127.0.0.2", false, 1, "first");
        Assert.That((again, known), Is.EqualTo((1, true)));
    }

    [TestCase(null, false, null)]
    [TestCase("", false, null)]
    [TestCase("x", false, null)]
    [TestCase("-1", false, null)]
    [TestCase("3", false, 3)]
    [TestCase("0", false, null)] // 0 is the instanced-content channel
    [TestCase("0", true, 0)]
    [TestCase("2", true, null)]
    public void TheNamedChannelIsAnIdOfTheRightKind(string? value, bool instancedContent, int? expected) {
        Assert.That(ChannelRegisterRules.NamedChannel(value, instancedContent), Is.EqualTo(expected));
    }

    [TestCase(0L, true)]
    [TestCase(ChannelRegisterRules.StartGraceMs, true)]
    [TestCase(ChannelRegisterRules.NamedChannelWaitMs, false)]
    public void AGameServerWaitsForItsNamedIdLongerThanTheStartGrace(long waitedMs, bool expected) {
        Assert.That(ChannelRegisterRules.AskForNamedChannelAgain(waitedMs), Is.EqualTo(expected));
    }

    // A Game server that stopped while it started (it never answered a health check) leaves an entry: once its
    // start grace is over, the next Game server started for that id gets it. Before, the entry stayed (pending
    // past its grace, then inactive with its monitor still running) and the id was refused until the World server
    // restarted.
    [Test]
    public void AGameServerThatStoppedWhileStarting_FreesItsIdAfterTheGrace() {
        var lookup = new ChannelClientLookup { StartGraceMs = 0 };
        Assert.That(lookup.Register("127.0.0.1", "127.0.0.2", false, 3, "stopped").channel, Is.EqualTo(3));

        int channel = -1;
        bool known = true;
        Assert.That(Within(8000, () => {
            (_, _, channel, known) = lookup.Register("127.0.0.1", "127.0.0.2", false, 3, "next");
            return channel == 3;
        }), Is.True);
        Assert.That(known, Is.False);
        // The same id stays the next one's: its own check is known.
        Assert.That(lookup.Register("127.0.0.1", "127.0.0.2", false, 3, "next").known, Is.True);
    }

    // The entry itself goes: its monitor ends (a Release build ends the monitor of a channel that went inactive;
    // a Debug build keeps it for a Game server that comes back).
    [Test]
    public void AStartingChannelPastItsGrace_IsInactive() {
        var lookup = new ChannelClientLookup { StartGraceMs = 0 };
        lookup.Register("127.0.0.1", "127.0.0.2", false, 4, "stopped");
#if DEBUG
        Assert.That(Within(8000, () => !lookup.TryGetActiveEndpoint(4, out _)), Is.True);
        Assert.That(lookup.ValidChannel(4), Is.True);
#else
        Assert.That(Within(8000, () => !lookup.ValidChannel(4)), Is.True);
#endif
    }

    // A starting channel inside its grace is not taken by a Game server named for its id, nor an inactive one by
    // a Game server on another address.
    [Test]
    public void ANamedIdIsNotTakenFromAStartingChannelOrAnotherAddress() {
        var lookup = new ChannelClientLookup();
        lookup.Register("127.0.0.1", "127.0.0.2", false, 5, "starting");
        Thread.Sleep(1500);
        Assert.That(lookup.Register("127.0.0.1", "127.0.0.2", false, 5, "next").channel, Is.EqualTo(-1));

#if DEBUG
        var late = new ChannelClientLookup { StartGraceMs = 0 };
        late.Register("127.0.0.1", "127.0.0.2", false, 6, "stopped");
        Assert.That(Within(8000, () => !late.TryGetActiveEndpoint(6, out _)), Is.True);
        Assert.That(late.Register("127.0.0.3", "127.0.0.2", false, 6, "elsewhere").channel, Is.EqualTo(-1));
#endif
    }

    private static bool Within(int ms, Func<bool> condition) {
        long end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end) {
            if (condition()) {
                return true;
            }
            Thread.Sleep(100);
        }
        return condition();
    }
}
