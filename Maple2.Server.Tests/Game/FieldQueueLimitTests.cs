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

// The packets that wait for the field's thread: taken in while a handler runs (FieldManager.QueuePacket,
// ProcessPackets).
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

    // The last packet's half second (Session.CutAfterSend) is not the field's: a quit that fails ends on another thread.
    [Test]
    public void AQuitThatFails_DoesNotHoldTheField() {
        test.SavingConfig(session);
        test.World.MoveError = new Grpc.Core.RpcException(new Grpc.Core.Status(Grpc.Core.StatusCode.Unavailable, "gone"));
        long start = Environment.TickCount64;
        new QuitHandler { World = test.World }.Handle(session, TestGameSession.Packet(writer => writer.WriteBool(false)));
        long took = Environment.TickCount64 - start;
        Assert.Multiple(() => {
            Assert.That(session.DropsPackets, Is.True, "nothing more of it is handled");
            Assert.That(took, Is.LessThan(450));
            Assert.That(SpinWait.SpinUntil(() => session.Closing, Long), Is.True, "and it is closed");
        });
    }
}
