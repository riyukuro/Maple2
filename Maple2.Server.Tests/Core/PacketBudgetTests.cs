using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;
using Kind = Maple2.Server.Core.Network.PacketBudget.Kind;
using Verdict = Maple2.Server.Core.Network.PacketBudget.Verdict;

namespace Maple2.Server.Tests.Core;

// The packets a connection may send (PacketBudget, PacketRouter). The counts are the most of recorded play, of both
// clients: in one second, in five and in sixty.
[NonParallelizable] // PacketBudget.Enforce is process wide
public class PacketBudgetTests {
    private static readonly (Kind Kind, int Second, int Five, int Minute)[] Played = [
        (Kind.Position, 270, 682, 5223),
        (Kind.Fight, 96, 318, 1634),
        (Kind.Clock, 28, 29, 79),
        (Kind.Request, 30, 32, 198),
    ];

    private bool enforce;

    [SetUp]
    public void Keep() {
        enforce = PacketBudget.Enforce;
        PacketBudget.Enforce = true;
    }

    [TearDown]
    public void PutBack() => PacketBudget.Enforce = enforce;

    private static int Taken(PacketBudget budget, Kind kind, int count, long now) =>
        Enumerable.Range(0, count).Count(i => budget.Take(kind, now, out _) == Verdict.Handle);

    [Test]
    public void OnlyLogTurnsItOff() {
        Assert.Multiple(() => {
            Assert.That(PacketBudget.IsLog(" Log "), Is.True);
            Assert.That(PacketBudget.IsLog(null), Is.False);
            Assert.That(PacketBudget.IsLog(""), Is.False);
            Assert.That(PacketBudget.IsLog("on"), Is.False);
        });
    }

    [TestCase(RecvOp.UserSync, Kind.Position)]
    [TestCase(RecvOp.RideSync, Kind.Position)]
    [TestCase(RecvOp.Skill, Kind.Fight)]
    [TestCase(RecvOp.Vibrate, Kind.Fight)]
    [TestCase(RecvOp.ResponseHeartbeat, Kind.Clock)]
    [TestCase(RecvOp.RequestTimeSync, Kind.Clock)]
    [TestCase(RecvOp.Shop, Kind.Request)]
    [TestCase(RecvOp.RequestItemInventory, Kind.Request)]
    [TestCase((RecvOp) 0xFFFF, Kind.Request)]
    public void EachPacketHasItsBudget(RecvOp op, Kind kind) {
        Assert.That(PacketBudget.KindOf(op), Is.EqualTo(kind));
    }

    // A line that stood still for 5 s gives back everything at once: three times the most of any 5 s passes, of all kinds
    // together, and so does the busiest second right after it.
    [Test]
    public void ALineHeldForFiveSeconds_AndReleased_Passes() {
        var budget = new PacketBudget();
        foreach ((Kind kind, int second, int five, _) in Played) {
            Assert.That(Taken(budget, kind, five * 3, 10_000), Is.EqualTo(five * 3), kind.ToString());
            for (int i = 0; i < second; i++) {
                Assert.That(budget.Take(kind, 10_000 + i * 1000 / second, out _), Is.EqualTo(Verdict.Handle), $"{kind} {i}");
            }
        }
    }

    // Held for 5 s and released again and again for ten minutes, at the rate of the busiest second all the time.
    [Test]
    public void ALineThatStopsAgainAndAgain_Passes() {
        var budget = new PacketBudget();
        for (long now = 0; now < 600_000; now += 5000) {
            foreach ((Kind kind, int second, _, _) in Played) {
                Assert.That(Taken(budget, kind, second * 5, now), Is.EqualTo(second * 5), $"{kind} at {now}");
            }
        }
    }

    // Three times the busiest minute, spread over it, never waits.
    [Test]
    public void ThreeTimesTheBusiestMinute_Passes() {
        var budget = new PacketBudget();
        foreach ((Kind kind, _, _, int minute) in Played) {
            int count = minute * 3;
            for (int i = 0; i < count * 10; i++) { // ten minutes
                Assert.That(budget.Take(kind, i * 60_000L / count, out _), Is.EqualTo(Verdict.Handle), $"{kind} {i}");
            }
        }
    }

    [Test]
    public void OverTheBudget_APositionIsDropped_AndARequestWaits() {
        var budget = new PacketBudget();
        Taken(budget, Kind.Position, PacketBudget.Position.Burst, 0);
        Taken(budget, Kind.Request, PacketBudget.Request.Burst, 0);
        Assert.Multiple(() => {
            Assert.That(budget.Take(Kind.Position, 0, out _), Is.EqualTo(Verdict.Drop));
            Assert.That(budget.Take(Kind.Request, 0, out long wait), Is.EqualTo(Verdict.Wait));
            Assert.That(wait, Is.EqualTo(PacketBudget.Request.RefillMs));
            Assert.That(budget.Take(Kind.Request, wait, out _), Is.EqualTo(Verdict.Handle));
            Assert.That(budget.Take(Kind.Fight, 0, out _), Is.EqualTo(Verdict.Handle), "the other budgets are full");
            Assert.That(budget.Take(Kind.Clock, 0, out _), Is.EqualTo(Verdict.Handle));
        });
    }

    private static int? SecondOfTheCut(PacketBudget budget, Kind kind, Func<int, int> packetsIn, int seconds) {
        for (int second = 0; second < seconds; second++) {
            int count = packetsIn(second);
            for (int i = 0; i < count; i++) {
                if (budget.Take(kind, second * 1000L + i * 1000L / count, out _) == Verdict.Disconnect) {
                    return second;
                }
            }
        }
        return null;
    }

    // Far over: no client draws that many frames.
    [Test]
    public void FarMorePositionsThanFrames_IsDisconnected() {
        int far = 1000 / PacketBudget.Position.RefillMs + PacketBudget.FarOverPositions + 100;
        int? cut = SecondOfTheCut(new PacketBudget(), Kind.Position, _ => far, 60);
        Assert.That(cut, Is.Not.Null);
        Assert.That(cut, Is.GreaterThanOrEqualTo(PacketBudget.FarOverSeconds));
    }

    // One flood, or one second in two, or a client that draws 3000 frames a second: dropped, never disconnected.
    [Test]
    public void AShortFloodOrManyFrames_IsNotDisconnected() {
        Assert.Multiple(() => {
            Assert.That(SecondOfTheCut(new PacketBudget(), Kind.Position, second => second < PacketBudget.FarOverSeconds ? 8000 : 60, 60), Is.Null);
            Assert.That(SecondOfTheCut(new PacketBudget(), Kind.Position, second => second % 2 == 0 ? 20_000 : 0, 60), Is.Null);
            Assert.That(SecondOfTheCut(new PacketBudget(), Kind.Position, _ => 3000, 120), Is.Null);
        });
    }

    // The receive thread waits for each packet over the budget, so a long queue of them takes long; that it does is no
    // reason to end the connection. Here each is asked for until it is taken, as the router does.
    [TestCase(Kind.Fight)]
    [TestCase(Kind.Clock)]
    [TestCase(Kind.Request)]
    public void PacketsThatWaitForAMinute_AreAllHandled(Kind kind) {
        (int burst, int refill) = kind switch {
            Kind.Fight => PacketBudget.Fight,
            Kind.Clock => PacketBudget.Clock,
            _ => PacketBudget.Request,
        };
        var budget = new PacketBudget();
        long now = 0;
        for (int i = 0; i < burst + 60_000 / refill; i++) {
            Verdict verdict;
            while ((verdict = budget.Take(kind, now, out long wait)) == Verdict.Wait) {
                now += wait;
            }
            Assert.That(verdict, Is.EqualTo(Verdict.Handle), $"packet {i} at {now} ms");
        }
        Assert.That(now, Is.GreaterThanOrEqualTo(59_000));
    }

    // Each packet of each player takes this way.
    [Test]
    public void APacketInTheBudget_AllocatesNothing() {
        var budget = new PacketBudget();
        Taken(budget, Kind.Position, 1, 0);
        const int count = 200_000;
        long allocated = 0;
        double ns = double.MaxValue;
        for (int round = 1; round <= 3; round++) {
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < count; i++) {
                budget.Take(PacketBudget.KindOf(RecvOp.UserSync), round * 1_000_000L + i, out _);
            }
            ns = Math.Min(ns, Stopwatch.GetElapsedTime(start).TotalNanoseconds / count);
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        TestContext.Out.WriteLine($"{ns:F1} ns per packet");
        Assert.That(allocated, Is.LessThan(count)); // the loop's own, not one object per packet
    }

    #region router
    private sealed class Requests : PacketHandler<GameSession> {
        public override RecvOp OpCode => RecvOp.Shop;
        public readonly List<int> Handled = [];
        public override void Handle(GameSession session, IByteReader packet) => Handled.Add(packet.ReadInt());
    }

    private static (GameSession Session, Requests Handler, Action<int> Send) Router() {
        GameSession session = new TestGameSession().Start();
        // Playing: the test session starts as one that has made the save of its move.
        typeof(GameSession).GetField("preMigrationSaved", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(session, false);
        var handler = new Requests();
        var router = new PacketRouter<GameSession>([handler]);
        return (session, handler, i => router.OnPacket(session, TestGameSession.Packet(writer => {
            writer.Write<RecvOp>(RecvOp.Shop);
            writer.WriteInt(i);
        })));
    }

    private static bool Cut(GameSession session) => session.Closing;

    // A purchase past the budget is not lost: it is handled in its turn once there is room.
    [Test]
    public void RequestsOverTheBudget_AreAllHandledInOrder() {
        (GameSession session, Requests handler, Action<int> send) = Router();
        int count = PacketBudget.Request.Burst + 40;
        long start = Environment.TickCount64;
        for (int i = 0; i < count; i++) {
            send(i);
        }
        Assert.Multiple(() => {
            Assert.That(handler.Handled, Is.EqualTo(Enumerable.Range(0, count)));
            Assert.That(Environment.TickCount64 - start, Is.GreaterThan(200), "the last ones waited");
            Assert.That(Cut(session), Is.False);
        });
    }

    [Test]
    public void LogOnly_HandlesEverythingAtOnce() {
        PacketBudget.Enforce = false;
        (GameSession session, Requests handler, Action<int> send) = Router();
        int count = PacketBudget.Request.Burst * 4;
        long start = Environment.TickCount64;
        for (int i = 0; i < count; i++) {
            send(i);
        }
        Assert.Multiple(() => {
            Assert.That(handler.Handled, Has.Count.EqualTo(count));
            Assert.That(Environment.TickCount64 - start, Is.LessThan(5000), "1,500 over would take 15 s to wait for");
            Assert.That(Cut(session), Is.False);
        });
    }

    private sealed class Lines : Serilog.Core.ILogEventSink {
        public readonly List<string> Seen = [];
        public void Emit(Serilog.Events.LogEvent line) {
            lock (Seen) {
                Seen.Add(line.RenderMessage());
            }
        }
    }

    // What the connection still had when it was disconnected writes no lines.
    [Test]
    public void AfterTheDisconnect_NoMoreLines() {
        var lines = new Lines();
        Serilog.ILogger before = Serilog.Log.Logger;
        Serilog.Log.Logger = new Serilog.LoggerConfiguration().WriteTo.Sink(lines).CreateLogger();
        try {
            (GameSession session, _, _) = Router();
            var router = new PacketRouter<GameSession>([]);
            // The last ten seconds were far over, and no position is left.
            void Set(string field, object value) => typeof(PacketBudget).GetField(field, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(session.PacketBudget, value);
            for (int i = 0; i < 2_000_000 && !session.Closing; i++) {
                Set("second", Environment.TickCount64 / 1000);
                Set("seconds", PacketBudget.FarOverSeconds);
                router.OnPacket(session, TestGameSession.Packet(writer => writer.Write<RecvOp>(RecvOp.UserSync)));
            }
            Assert.That(session.Closing, Is.True);
            int Rate() => lines.Seen.Count(line => line.StartsWith("Packet rate"));
            int atTheCut = Rate();
            for (int i = 0; i < 20_000; i++) {
                router.OnPacket(session, TestGameSession.Packet(writer => writer.Write<RecvOp>(RecvOp.UserSync)));
            }
            Assert.Multiple(() => {
                Assert.That(atTheCut, Is.GreaterThan(0));
                Assert.That(Rate(), Is.EqualTo(atTheCut));
            });
        } finally {
            Serilog.Log.Logger = before;
        }
    }

    // A session that closes meanwhile ends the wait, and the packet is not handled.
    [Test]
    public void ACloseEndsTheWait() {
        (GameSession session, Requests handler, Action<int> send) = Router();
        for (int i = 0; i < PacketBudget.Request.Burst; i++) {
            send(i);
        }
        int handled = handler.Handled.Count;
        typeof(Session).GetField("disconnecting", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(session, 1);
        // What came back meanwhile.
        for (int i = 0; i < 10_000 && session.PacketBudget.Take(Kind.Request, Environment.TickCount64, out _) == Verdict.Handle; i++) { }
        send(-1);
        Assert.That(handler.Handled, Has.Count.EqualTo(handled));
    }
    #endregion
}
