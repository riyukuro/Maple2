using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game;

// The packets that wait for the field's thread: taken in while a handler runs, bounded for each player, dropped with the
// field (FieldManager.QueuePacket, ProcessPackets; FieldQueueLimit).
[NonParallelizable] // PacketBudget.Enforce is process wide
public class FieldQueueLimitTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(10);

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private FieldManager field = null!;
    private bool enforce;

    private sealed class Numbered(RecvOp op, List<int> handled) : FieldPacketHandler {
        public Action<int> Run = _ => { };
        public override RecvOp OpCode => op;
        public override void Handle(GameSession session, IByteReader packet) {
            int number = packet.ReadInt();
            lock (handled) {
                handled.Add(number);
            }
            Run(number);
        }
    }

    private readonly List<int> handled = [];
    private Numbered move = null!;
    private Numbered buy = null!;

    [SetUp]
    public void Start() {
        enforce = PacketBudget.Enforce;
        PacketBudget.Enforce = true;
        test = new TestGameSession();
        Playing(test.Start());
        field = session.Field!;
        FieldInfo queued = typeof(FieldManager).GetField("queuedPackets", Any)!;
        queued.SetValue(field, Activator.CreateInstance(queued.FieldType));
        handled.Clear();
        move = new Numbered(RecvOp.UserSync, handled);
        buy = new Numbered(RecvOp.Shop, handled);
    }

    [TearDown]
    public void PutBack() => PacketBudget.Enforce = enforce;

    // The test session starts as one that has made the save of its move.
    private static GameSession Playing(GameSession session) {
        typeof(GameSession).GetField("preMigrationSaved", Any)!.SetValue(session, false);
        session.State = SessionState.Connected;
        return session;
    }

    private static void Send(GameSession from, FieldPacketHandler handler, int number, int size = 4) =>
        Assert.That(handler.TryHandleDeferred(from, TestGameSession.Packet(writer => {
            writer.WriteInt(number);
            writer.WriteBytes(new byte[size - 4]);
        })), Is.True);

    private void Update() => typeof(FieldManager).GetMethod("ProcessPackets", Any)!.Invoke(field, null);

    private int Queued => ((ICollection) typeof(FieldManager).GetField("queuedPackets", Any)!.GetValue(field)!).Count;

    // A packet keeps the time it came at and the silence before it, however late the field handles it.
    [Test]
    public void APacketKeepsItsTimes() {
        typeof(Maple2.Server.Core.Network.Session).GetField("sendGap", Any)!.SetValue(session, new SendGap());
        MethodInfo mark = typeof(Maple2.Server.Core.Network.Session).GetMethod("MarkPacket", Any)!;
        var times = new List<(long, long)>();
        var timed = new Timed(times);
        foreach (long now in new long[] { 1000, 1050, 4000, 4010 }) {
            mark.Invoke(session, [now]);
            Send(session, timed, 1);
        }
        Update();
        Assert.That(times, Is.EqualTo(new[] { (1000L, 1000L), (1050L, 1050L), (4000L, 1050L), (4010L, 1050L) }));
    }

    private sealed class Timed(List<(long, long)> times) : FieldPacketHandler {
        public override RecvOp OpCode => RecvOp.Skill;
        public override void Handle(GameSession session, IByteReader packet) => times.Add(packet.Times(0));
    }

    // A receive thread that has a packet for the field does not wait for the handler the field is in.
    [Test]
    public void WhileAHandlerRuns_APacketIsTakenIn() {
        using var inHandler = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        buy.Run = number => {
            if (number == 1) {
                inHandler.Set();
                release.Wait(Long);
            }
        };
        Send(session, buy, 1);
        Task update = Task.Run(Update);
        Assert.That(inHandler.Wait(Long), Is.True);

        Task next = Task.Run(() => Send(session, buy, 2));
        bool taken = next.Wait(TimeSpan.FromSeconds(2));
        release.Set();
        Assert.Multiple(() => {
            Assert.That(taken, Is.True);
            Assert.That(update.Wait(Long), Is.True);
        });
        Update();
        Assert.That(handled, Is.EqualTo(new[] { 1, 2 }));
    }

    // The most of recorded play for a field in five seconds, three times over and at once: all handled, in order.
    [Test]
    public void AHeldLineReleased_IsHandledWholeAndInOrder() {
        const int count = 682 * 3;
        for (int i = 0; i < count; i++) {
            Send(session, i % 8 == 0 ? buy : move, i);
        }
        int updates = 0;
        while (Queued > 0) {
            Update();
            Assert.That(++updates, Is.LessThan(100));
        }
        Assert.Multiple(() => {
            Assert.That(handled, Is.EqualTo(Enumerable.Range(0, count)));
            Assert.That(updates, Is.EqualTo((count + FieldQueueLimit.PerUpdate - 1) / FieldQueueLimit.PerUpdate));
            Assert.That(session.QueuedForField.Packets, Is.Zero);
            Assert.That(session.QueuedForField.Bytes, Is.Zero);
        });
    }

    // A line that was held for long gives back all at once: what the packet budget passes, the field takes.
    [Test]
    public void WhatTheBudgetPassesAtOnce_IsNeverRefused() {
        int count = 0;
        for (int i = 0; i < PacketBudget.Position.Burst; i++) {
            Send(session, move, count++);
        }
        for (int i = 0; i < PacketBudget.Fight.Burst + PacketBudget.Clock.Burst + PacketBudget.Request.Burst - 1; i++) {
            Send(session, buy, count++);
        }
        Assert.That(Queued, Is.EqualTo(count));
        Task last = Task.Run(() => Send(session, buy, count++));
        Assert.That(last.Wait(Long), Is.True);
        while (Queued > 0) {
            Update();
        }
        Assert.That(handled, Is.EqualTo(Enumerable.Range(0, count)));
    }

    // What one player sends does not hold up the others: they are handled in the same update.
    [Test]
    public void OnePlayersPackets_DoNotHoldUpAnother() {
        GameSession other = Playing(new TestGameSession().Start());
        typeof(GameSession).GetProperty("Field", Any)!.SetValue(other, field);
        for (int i = 0; i < FieldQueueLimit.PerUpdate + 100; i++) {
            Send(session, move, i);
        }
        Send(other, buy, -7);
        Update();
        Assert.Multiple(() => {
            Assert.That(handled, Has.Count.EqualTo(FieldQueueLimit.PerUpdate + 1));
            Assert.That(handled, Does.Contain(-7));
            Assert.That(Queued, Is.EqualTo(100));
        });
    }

    // A player who leaves for another field in the middle of a batch: this field ends its packets in the same update, as it
    // did without the share, and not beside the new field in the next ones.
    [Test]
    public void AfterAMove_TheOldFieldKeepsNothingBack() {
        FieldManager next = Playing(new TestGameSession().Start()).Field!;
        buy.Run = number => {
            if (number == 0) {
                typeof(GameSession).GetProperty("Field", Any)!.SetValue(session, next);
            }
        };
        const int count = FieldQueueLimit.PerUpdate + 100;
        for (int i = 0; i < count; i++) {
            Send(session, buy, i);
        }
        Update();
        Assert.Multiple(() => {
            Assert.That(handled, Is.EqualTo(Enumerable.Range(0, count)));
            Assert.That(Queued, Is.Zero);
        });
    }

    [Test]
    public void OverTheBound_APositionIsDropped_AndAPurchaseIsHandledLater() {
        for (int i = 0; i < FieldQueueLimit.Positions + 500; i++) {
            Send(session, move, i);
        }
        Assert.That(Queued, Is.EqualTo(FieldQueueLimit.Positions));
        for (int i = FieldQueueLimit.Positions; i < FieldQueueLimit.Packets; i++) {
            Send(session, buy, 100_000 + i);
        }
        Assert.That(Queued, Is.EqualTo(FieldQueueLimit.Packets));

        Task waits = Task.Run(() => Send(session, buy, -1));
        Assert.That(waits.Wait(200), Is.False, "no room: the receive thread waits");
        Update();
        Assert.That(waits.Wait(Long), Is.True);
        while (Queued > 0) {
            Update();
        }
        Assert.Multiple(() => {
            Assert.That(handled[^1], Is.EqualTo(-1), "handled, after all that was sent before it");
            Assert.That(handled, Has.Count.EqualTo(FieldQueueLimit.Packets + 1));
            Assert.That(session.QueuedForField.Packets, Is.Zero);
        });
    }

    [Test]
    public void TheBytesAreBoundedToo_ButOnePacketAlwaysFits() {
        const int size = 1 << 20;
        for (int i = 0; i < 4; i++) {
            Send(session, buy, i, size);
        }
        Task waits = Task.Run(() => Send(session, buy, 4, size));
        Assert.That(waits.Wait(200), Is.False);
        Update();
        Assert.Multiple(() => {
            Assert.That(waits.Wait(Long), Is.True);
            Assert.That(FieldQueueLimit.HasRoom(PacketBudget.Kind.Request, 0, 0, FieldQueueLimit.Bytes * 2), Is.True);
        });
    }

    [Test]
    public void ACloseEndsTheWaitForRoom() {
        for (int i = 0; i < FieldQueueLimit.Packets; i++) {
            Send(session, buy, i);
        }
        Task waits = Task.Run(() => Send(session, buy, -1));
        Assert.That(waits.Wait(100), Is.False);
        typeof(GameSession).GetField("packetsClosed", Any)!.SetValue(session, true);
        Assert.Multiple(() => {
            Assert.That(waits.Wait(Long), Is.True);
            Assert.That(Queued, Is.EqualTo(FieldQueueLimit.Packets));
        });
    }

    // The connection is lost while a packet waits: the packet is counted as received, so it is kept, and the wait ends
    // at once (the hold of the session gives the receive thread 5 s).
    [Test]
    public void ALossEndsTheWait_AndThePacketIsKept() {
        for (int i = 0; i < FieldQueueLimit.Packets; i++) {
            Send(session, buy, i);
        }
        Task waits = Task.Run(() => Send(session, buy, -1));
        Assert.That(waits.Wait(100), Is.False);
        FieldInfo held = typeof(Session).GetField("held", Any)!;
        held.SetValue(session, true);
        Assert.That(waits.Wait(TimeSpan.FromSeconds(4)), Is.True);
        held.SetValue(session, false);
        while (Queued > 0) {
            Update();
        }
        Assert.That(handled[^1], Is.EqualTo(-1));
    }

    // The heartbeat round ends a session that is silent for 90 s: one whose packet waits here is not.
    [Test]
    public void AClientWhosePacketWaits_IsNotSilent() {
        for (int i = 0; i < FieldQueueLimit.Packets; i++) {
            Send(session, buy, i);
        }
        Task waits = Task.Run(() => Send(session, buy, -1));
        Assert.That(waits.Wait(100), Is.False);
        long before = Environment.TickCount64;
        typeof(Session).GetField("lastReceivedMs", Any)!.SetValue(session, before - 89_000);
        Assert.That(SpinWait.SpinUntil(() => session.LastReceivedMs >= before, Long), Is.True);
        long marked = session.LastReceivedMs;
        Assert.That(waits.Wait(100), Is.False);
        Assert.That(session.LastReceivedMs, Is.EqualTo(marked), "not at each look");
        Update();
        Assert.That(waits.Wait(Long), Is.True);
    }

    private sealed class Awaited(Numbered inner) : FieldPacketHandler {
        public override RecvOp OpCode => RecvOp.RequestQuit;
        public override bool TryHandleDeferred(GameSession session, IByteReader reader) => QueueAndWait(session, reader);
        public override void Handle(GameSession session, IByteReader packet) => inner.Handle(session, packet);
    }

    // The player moved while the packet of a further move waited for room: it is queued on the new field, and the receive
    // thread waits for that one.
    [Test]
    public void AMoveThatWaitedForRoom_IsAwaitedOnTheNewField() {
        for (int i = 0; i < FieldQueueLimit.Packets; i++) {
            Send(session, buy, i);
        }
        Task waits = Task.Run(() => Send(session, new Awaited(buy), -1));
        Assert.That(waits.Wait(100), Is.False);

        FieldManager old = field;
        FieldManager next = Playing(new TestGameSession().Start()).Field!;
        FieldInfo queued = typeof(FieldManager).GetField("queuedPackets", Any)!;
        queued.SetValue(next, Activator.CreateInstance(queued.FieldType));
        typeof(GameSession).GetProperty("Field", Any)!.SetValue(session, next);
        Update(); // the old field: room again
        field = next;
        Assert.That(SpinWait.SpinUntil(() => Queued > 0, Long), Is.True);
        Assert.That(waits.Wait(300), Is.False, "the move is not handled yet");
        Update();
        Assert.Multiple(() => {
            Assert.That(waits.Wait(Long), Is.True);
            Assert.That(handled[^1], Is.EqualTo(-1));
            Assert.That(old, Is.Not.SameAs(next));
        });
    }

    // A field that takes nothing any more ends the session, so its client does not wait for an answer for ever.
    [Test]
    public void AFieldThatStands_EndsTheSession() {
        TimeSpan before = FieldQueueLimit.RoomWait;
        FieldQueueLimit.RoomWait = TimeSpan.FromMilliseconds(100);
        try {
            for (int i = 0; i < FieldQueueLimit.Packets; i++) {
                Send(session, buy, i);
            }
            Task waits = Task.Run(() => Send(session, buy, -1));
            Assert.Multiple(() => {
                Assert.That(waits.Wait(Long), Is.True);
                Assert.That(session.Closing, Is.True);
            });
        } finally {
            FieldQueueLimit.RoomWait = before;
        }
    }

    [Test]
    public void LogOnly_TakesAndHandlesEverything() {
        PacketBudget.Enforce = false;
        int count = FieldQueueLimit.Packets + 500;
        for (int i = 0; i < count; i++) {
            Send(session, move, i);
        }
        Update();
        Assert.That(handled, Is.EqualTo(Enumerable.Range(0, count)));
    }

    // A field that has ended drops what waits, and what comes later.
    [Test]
    public void AfterTheField_NothingWaits() {
        for (int i = 0; i < 10; i++) {
            Send(session, buy, i);
        }
        typeof(FieldManager).GetMethod("EndPackets", Any)!.Invoke(field, null);
        Send(session, buy, 10);
        Update();
        Assert.Multiple(() => {
            Assert.That(handled, Is.Empty);
            Assert.That(Queued, Is.Zero);
            Assert.That(session.QueuedForField.Packets, Is.Zero);
            Assert.That(session.QueuedForField.Bytes, Is.Zero);
        });
    }

    // The last packet's half second (Session.CutAfterSend) is not the field's: a quit that fails ends on another thread.
    [Test]
    public void AQuitThatFails_DoesNotHoldTheField() {
        // The best of a few: a busy machine may take long for one, the half second would be in each.
        long best = long.MaxValue;
        for (int i = 0; i < 6 && best >= 450; i++) {
            if (i > 0) {
                test = new TestGameSession();
                Playing(test.Start());
            }
            test.SavingConfig(session);
            // The save fails: that ends the session (a World that refuses the quit does not).
            test.FailSave = _ => true;
            long start = Environment.TickCount64;
            new QuitHandler { World = test.World }.Handle(session, TestGameSession.Packet(writer => writer.WriteBool(false)));
            best = Math.Min(best, Environment.TickCount64 - start);
            Assert.That(session.DropsPackets, Is.True, "nothing more of it is handled");
            Assert.That(SpinWait.SpinUntil(() => session.Closing, Long), Is.True, "and it is closed");
        }
        Assert.That(best, Is.LessThan(450));
    }
}
