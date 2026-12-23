using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game;

// A store whose commit threw and whose rows cannot be read ends the session. The handler that made the store answers
// its error after it, and a closed session sends nothing: the end waits for the handler, so the player gets the answer.
public class UnknownStoreAnswerTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class InlineAction(Action run) : PacketHandler<GameSession> {
        public override RecvOp OpCode => RecvOp.Guild;
        public override void Handle(GameSession session, IByteReader packet) => run();
    }

    private sealed class FieldAction(Action run) : FieldPacketHandler {
        public override RecvOp OpCode => RecvOp.RequestQuit;
        public override void Handle(GameSession session, IByteReader packet) => run();
    }

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private readonly List<string> sent = [];

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.SetTable(new UgcHousingPointRewardTable(new Dictionary<int, UgcHousingPointRewardTable.Entry>()));
        test.SetTable(new MasteryUgcHousingTable(new Dictionary<int, MasteryUgcHousingTable.Entry> { [1] = new(1, 0, 0) }));
        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>>()));
        test.Start();
        session.Housing.InitNewHome("home", null);
        test.EnterHome();
        session.Field!.Players.Clear();
        // Plays on, as a live session does (the test session starts as saved for a move).
        typeof(GameSession).GetField("preMigrationSaved", Any)!.SetValue(session, false);
        session.State = SessionState.Connected;
        sent.Clear();
        test.OnSend = packet => {
            lock (sent) {
                sent.Add(Convert.ToHexString(packet));
            }
        };
    }

    [TearDown]
    public void TearDown() => DatabaseRequest<Ms2Context>.CommitFault = null;

    private bool Ended(TimeSpan wait) => SpinWait.SpinUntil(() =>
        (int) typeof(Maple2.Server.Core.Network.Session).GetField("disconnecting", Any)!.GetValue(session)! == 1, wait);

    private int Count(ByteWriter answer) {
        string hex = Convert.ToHexString(answer.ToArray());
        lock (sent) {
            return sent.Count(packet => packet == hex);
        }
    }

    // The next commit lands, its answer is lost, and the database cannot be asked whether it landed.
    private void LoseTheEnd() {
        session.MarkReadFault = () => throw new InvalidOperationException("the row cannot be read");
        DatabaseRequest<Ms2Context>.CommitFault = after => {
            if (after) {
                DatabaseRequest<Ms2Context>.CommitFault = null;
                throw new InvalidOperationException("the commit's answer was lost");
            }
        };
    }

    // Sends two packets whose handler runs step, on the receive thread or in the field's packet batch. Returns whether the
    // session ended while the first one was handled, and how many were handled: the second comes after a store that ended
    // unknown and is dropped.
    private (bool EndedInside, int Handled) RunInHandler(bool fieldBatch, Action step) {
        bool endedInside = false;
        int handled = 0;
        Action run = () => {
            if (++handled > 1) return;
            step();
            endedInside = Ended(TimeSpan.FromMilliseconds(300));
        };
        if (fieldBatch) {
            var handler = new FieldAction(run);
            FieldManager field = session.Field!;
            FieldInfo queued = typeof(FieldManager).GetField("queuedPackets", Any)!;
            if (queued.GetValue(field) == null) {
                queued.SetValue(field, Activator.CreateInstance(queued.FieldType));
            }
            Assert.That(handler.TryHandleDeferred(session, TestGameSession.Packet(_ => { })), Is.True);
            Assert.That(handler.TryHandleDeferred(session, TestGameSession.Packet(_ => { })), Is.True);
            typeof(FieldManager).GetMethod("ProcessPackets", Any)!.Invoke(field, null);
        } else {
            var handler = new InlineAction(run);
            var router = new PacketRouter<GameSession>(new PacketHandler<GameSession>[] { handler });
            for (int i = 0; i < 2; i++) {
                router.OnPacket(session, TestGameSession.Packet(writer => writer.WriteShort((short) RecvOp.Guild)));
            }
        }
        return (endedInside, handled);
    }

    // A purchase: its caller answers the error after TrySavePurchase, on either thread.
    [TestCase(false)]
    [TestCase(true)]
    public void Purchase_TheAnswerIsSentBeforeTheEnd(bool fieldBatch) {
        ByteWriter answer = CubePacket.Error(UgcMapError.s_ugcmap_db);
        bool stored = true;

        (bool endedInside, int handled) = RunInHandler(fieldBatch, () => {
            LoseTheEnd();
            stored = session.TrySavePurchase(_ => true);
            session.Send(answer);
        });

        Assert.Multiple(() => {
            Assert.That(stored, Is.False);
            Assert.That(session.StoreUnknown, Is.True);
            Assert.That(endedInside, Is.False, "the session ends after the handler");
            Assert.That(Count(answer), Is.EqualTo(1), "the answer is sent once");
            Assert.That(handled, Is.EqualTo(1), "the packet after the store is dropped");
            Assert.That(Ended(TimeSpan.FromSeconds(10)), Is.True);
        });
    }

    // The save of the home to a layout slot (46) and of a blueprint (64).
    [TestCase(46, false)]
    [TestCase(46, true)]
    [TestCase(64, false)]
    [TestCase(64, true)]
    public void SaveToASlot_TheAnswerIsSentOnceBeforeTheEnd(byte command, bool fieldBatch) {
        ByteWriter answer = CubePacket.SaveLayoutError(UgcMapError.s_ugcmap_db, blueprint: command == 64);

        (bool endedInside, int handled) = RunInHandler(fieldBatch, () => {
            LoseTheEnd();
            new RequestCubeHandler { TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => {
                writer.WriteByte(command);
                writer.WriteInt(2);
                writer.WriteUnicodeString("second");
            }));
        });

        Assert.Multiple(() => {
            Assert.That(session.StoreUnknown, Is.True);
            Assert.That(endedInside, Is.False, "the session ends after the handler");
            Assert.That(Count(answer), Is.EqualTo(1), "the answer is sent once");
            Assert.That(handled, Is.EqualTo(1), "the packet after the store is dropped");
            Assert.That(session.Player.Value.Home.Layouts.Concat(session.Player.Value.Home.Blueprints), Is.Empty);
            Assert.That(Ended(TimeSpan.FromSeconds(10)), Is.True);
        });
    }
}
