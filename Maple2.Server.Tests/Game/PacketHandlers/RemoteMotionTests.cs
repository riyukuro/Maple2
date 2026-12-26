using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The early copy of a movement record (extension command RemoteMotion): passed on in the field's packet order to the
// players whose connection agreed on it, and to nobody else; the player's own state on the server comes from the
// UserSync and RideSync alone.
[NonParallelizable]
public class RemoteMotionTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static readonly ExtensionSet On = ExtensionSet.Of(ServerExtension.RemoteMotion);

    private MoveCheckMode before;

    [SetUp]
    public void LogOnly() {
        before = MoveCheckSetting.Mode;
        MoveCheckSetting.Mode = MoveCheckMode.LogOnly;
    }

    [TearDown]
    public void Restore() => MoveCheckSetting.Mode = before;

    private static void Agree(TestGameSession test, ExtensionSet set) =>
        typeof(Maple2.Server.Core.Network.Session).GetProperty(nameof(Maple2.Server.Core.Network.Session.Extensions))!.SetValue(test.Session, set);

    // The sender, a player that agreed on the extension and one that did not (the original client), in one field.
    private static (TestGameSession Sender, TestGameSession Capable, TestGameSession Original) Field() {
        TestGameSession sender = SyncNumberTests.Start(), capable = SyncNumberTests.Start(), original = SyncNumberTests.Start();
        Agree(sender, On);
        Agree(capable, On);
        var players = (IDictionary<int, FieldPlayer>) typeof(FieldManager).GetProperty(nameof(FieldManager.Players), Any)!.GetValue(sender.Session.Field)!;
        players[900001] = capable.Session.Player;
        players[900002] = original.Session.Player;
        return (sender, capable, original);
    }

    private static void Record(IByteWriter writer, ActorState state, short x, byte subState = 0) {
        writer.WriteByte((byte) state);
        writer.WriteByte(subState);
        writer.WriteSyncFlagsFirst();
        writer.WriteShort(x);
        writer.WriteShort(200);
        writer.WriteShort(300);
        writer.WriteShort(900);
        writer.WriteByte(9);
        writer.WriteShort(1);
        writer.WriteShort(2);
        writer.WriteShort(3);
        writer.WriteByte(2);
        writer.WriteShort(4);
        writer.WriteShort(5);
        writer.WriteSyncFlagsLast();
        writer.WriteInt(6);
    }

    private static ByteReader Copy(short x, bool ride = false, byte number = 0, ActorState state = ActorState.Jump, byte subState = 0) =>
        TestGameSession.Packet(writer => {
            writer.WriteByte((byte) ExtensionCommand.RemoteMotion);
            writer.WriteBool(ride);
            writer.WriteByte(number);
            Record(writer, state, x, subState);
            writer.WriteInt(111);
        });

    private static void Handle(TestGameSession test, ByteReader packet) => new ExtensionHandler.RemoteMotionHandler().Handle(test.Session, packet);

    private static byte[] Relayed(TestGameSession sender, bool ride, ActorState state, short x) {
        var writer = new ByteWriter();
        writer.Write<SendOp>(SendOp.Extension);
        writer.WriteByte((byte) ExtensionCommand.RemoteMotion);
        writer.WriteBool(ride);
        writer.WriteInt(sender.Session.Player.ObjectId);
        Record(writer, state, x);
        return writer.ToArray();
    }

    // The client's numbers: 3 is its Design Lab script, so a copy sent as 3 would be read as one.
    [Test]
    public void TheCommandNumberIsTheClients() {
        Assert.That((byte) ExtensionCommand.RemoteMotion, Is.EqualTo(4));
        Assert.That(Enum.GetNames<ExtensionCommand>().Length, Is.EqualTo(Enum.GetValues<ExtensionCommand>().Distinct().Count()));
    }

    [Test]
    public void ACopyGoesToThePlayersThatAgreedOnly() {
        (TestGameSession sender, TestGameSession capable, TestGameSession original) = Field();

        Handle(sender, Copy(100));

        Assert.Multiple(() => {
            Assert.That(capable.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(Relayed(sender, false, ActorState.Jump, 100)) }));
            Assert.That(original.TakeSent(), Is.Empty);
            Assert.That(sender.TakeSent(), Is.Empty);
            Assert.That(sender.Session.Player.Position, Is.EqualTo(Vector3.Zero), "the copy does not move the player");
        });
    }

    // The sync itself is sent to every other player as before, whether they agreed or not.
    [Test]
    public void TheSyncIsStillSentToEveryone() {
        (TestGameSession sender, TestGameSession capable, TestGameSession original) = Field();

        Handle(sender, Copy(100));
        capable.TakeSent();
        SyncNumberTests.UserSync(sender, 0, 100);

        List<byte[]> toCapable = capable.TakeSent(), toOriginal = original.TakeSent();
        Assert.Multiple(() => {
            Assert.That(toOriginal.Select(TestGameSession.Op), Is.EqualTo(new[] { SendOp.UserSync }));
            Assert.That(toCapable, Is.EqualTo(toOriginal));
            Assert.That(sender.Session.Player.Position.X, Is.EqualTo(100).Within(0.01f));
        });
    }

    // Through the field's packet queue as UserSync, not on the receive thread; without the agreement the packet is dropped.
    [TestCase(true)]
    [TestCase(false)]
    public void ACopyWaitsInTheFieldsQueue(bool agreed) {
        (TestGameSession sender, TestGameSession capable, _) = Field();
        Agree(sender, agreed ? On : ExtensionSet.Implemented);
        FieldInfo field = typeof(FieldManager).GetField("queuedPackets", Any)!;
        var queue = new List<(FieldPacketHandler handler, Maple2.Server.Game.Session.GameSession session, ByteReader reader)>();
        field.SetValue(sender.Session.Field, queue);

        bool taken = new ExtensionHandler().TryHandleDeferred(sender.Session, Copy(100));
        Assert.That(taken, Is.True);
        Assert.That(capable.TakeSent(), Is.Empty);
        Assert.That(queue, Has.Count.EqualTo(agreed ? 1 : 0));
        foreach ((FieldPacketHandler handler, Maple2.Server.Game.Session.GameSession session, ByteReader reader) in queue) {
            handler.Handle(session, reader);
        }
        Assert.That(capable.TakeSent(), Has.Count.EqualTo(agreed ? 1 : 0));
    }

    // One client cannot flood the players of its field: the copies over the burst are not queued, another player's are.
    [Test]
    public void AFloodOfCopiesIsNotQueued() {
        (TestGameSession sender, TestGameSession capable, _) = Field();
        FieldInfo field = typeof(FieldManager).GetField("queuedPackets", Any)!;
        var queue = new List<(FieldPacketHandler handler, Maple2.Server.Game.Session.GameSession session, ByteReader reader)>();
        field.SetValue(sender.Session.Field, queue);
        field.SetValue(capable.Session.Field, queue);
        var handler = new ExtensionHandler();

        long start = Environment.TickCount64;
        for (int i = 0; i < 1000; i++) {
            Assert.That(handler.TryHandleDeferred(sender.Session, Copy((short) i)), Is.True, "handled, not passed to the receive thread's handler");
        }
        // one more for each refill time the loop itself took
        long most = Maple2.Server.Game.Session.GameSession.EarlyCopyBurst
                    + (Environment.TickCount64 - start) / Maple2.Server.Game.Session.GameSession.EarlyCopyRefillMs + 1;
        Assert.That(queue.Count, Is.InRange(Maple2.Server.Game.Session.GameSession.EarlyCopyBurst, most));

        int before = queue.Count;
        handler.TryHandleDeferred(capable.Session, Copy(1));
        Assert.That(queue, Has.Count.EqualTo(before + 1), "each sender has its own limit");
    }

    // The limit is far above play (0.5 to 2 copies a second): ten a second for a minute all go on.
    [Test]
    public void ALivelyPlayerIsNotLimited() {
        TestGameSession test = SyncNumberTests.Start();
        Assert.That(Enumerable.Range(0, 600).All(i => test.Session.TakesEarlyCopy(1000 + i * 100L)), Is.True);
    }

    [Test]
    public void TheOtherCommandsAreNotQueued() {
        TestGameSession test = SyncNumberTests.Start();
        Agree(test, ExtensionSet.Implemented.Union(On));

        Assert.That(new ExtensionHandler().TryHandleDeferred(test.Session, TestGameSession.Packet(writer => writer.WriteByte((byte) ExtensionCommand.ChannelLoad))), Is.False);
        Assert.That(new ExtensionHandler().TryHandleDeferred(test.Session, TestGameSession.Packet(_ => { })), Is.False);
    }

    // As the syncs: an old sync number after a portal move, a sub state the other clients' reader fails on.
    [Test]
    public void AStaleOrUnreadableCopyIsDropped() {
        (TestGameSession sender, TestGameSession capable, _) = Field();
        sender.Session.Send(PortalPacket.MoveByPortal(sender.Session.Player, new Vector3(10, 20, 30), Vector3.Zero));

        Handle(sender, Copy(100, number: 0));
        Assert.That(capable.TakeSent(), Is.Empty, "written before the move");
        Handle(sender, Copy(100, number: 1, subState: 200));
        Assert.That(capable.TakeSent(), Is.Empty, "unreadable");
        Handle(sender, Copy(100, number: 1));
        Assert.That(capable.TakeSent(), Has.Count.EqualTo(1));
    }

    // A rider's walk goes on as written, as in RideSync, so that the copy equals the record that follows.
    [Test]
    public void ARideCopyNeedsARide() {
        (TestGameSession sender, TestGameSession capable, _) = Field();

        Handle(sender, Copy(100, ride: true, state: ActorState.Walk));
        Assert.That(capable.TakeSent(), Is.Empty, "no ride");

        sender.Session.Ride = new RideManager(sender.Session) { Ride = NewRide(sender.Session.Player.ObjectId) };
        Handle(sender, Copy(100, ride: true, state: ActorState.Walk));
        Assert.That(capable.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(Relayed(sender, true, ActorState.Walk, 100)) }));
    }

    // The record of the mount reaches the others in the walk state it was written in (a retail server's 3119 records of
    // moving mounts are all state 2, none 33): they give it to the mount, which has no ride state (ridee.cpp:365-374).
    // The server's own state of the rider is Ride.
    [TestCase((byte) 23)]
    [TestCase((byte) 24)]
    public void AWalkingMountsRecordGoesOnAsWritten(byte subState) {
        (TestGameSession sender, _, TestGameSession original) = Field();
        sender.Session.Ride = new RideManager(sender.Session) { Ride = NewRide(sender.Session.Player.ObjectId) };

        new RideSyncHandler().Handle(sender.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(0);
            writer.WriteInt(1000);
            writer.WriteInt(2000);
            writer.WriteByte(1);
            Record(writer, ActorState.Walk, 100, subState);
            writer.WriteSyncTick(111);
        }));

        byte[] sent = original.TakeSent().Single(packet => TestGameSession.Op(packet) == SendOp.RideSync);
        var record = new ByteWriter();
        Record(record, ActorState.Walk, 100, subState);
        Assert.That(Convert.ToHexString(sent), Does.EndWith(Convert.ToHexString(record.ToArray())));
        Assert.That(sender.Session.Player.State, Is.EqualTo(ActorState.Ride));
    }

    // MS2_MOVE_CHECKS=enforce: a copy too far from the last position is not passed on, changes nothing in the move
    // window and is not answered; the sync that follows is refused and answered as before.
    [Test]
    public void AFarCopyIsNotPassedOnWhenMovesAreEnforced() {
        MoveCheckSetting.Mode = MoveCheckMode.Enforce;
        (TestGameSession sender, TestGameSession capable, _) = Field();
        Handle(sender, Copy(9000));
        Assert.That(capable.TakeSent(), Has.Count.EqualTo(1), "nothing to measure from yet");
        SyncNumberTests.UserSync(sender, 0, 100);
        capable.TakeSent();

        Handle(sender, Copy(5000));
        Assert.That(capable.TakeSent(), Is.Empty);
        Assert.That(sender.TakeSent(), Is.Empty);
        Assert.That(sender.Session.Player.Moves.Fast, Is.Zero);
        Handle(sender, Copy(300));
        Assert.That(capable.TakeSent(), Has.Count.EqualTo(1));

        SyncNumberTests.UserSync(sender, 0, 5000);
        Assert.That(sender.TakeSentOps(), Is.EqualTo(new[] { SendOp.UserMoveByPortal, SendOp.SyncNumber }));
        Assert.That(capable.TakeSent().Select(TestGameSession.Op), Does.Not.Contain(SendOp.UserSync));
    }

    private static Ride NewRide(int ownerId) {
        var metadata = new RideMetadata(1, "", new RideMetadataBasic(RideOnType.Default, 0, 0, 0, false, 0, 1),
            new RideMetadataSpeed(5.25f, 8f, 10f, 3.5f), new Dictionary<BasicAttribute, long>());
        return new Ride(ownerId, metadata, new RideOnAction(1, ownerId));
    }
}
