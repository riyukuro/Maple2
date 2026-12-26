using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Tools.Collision;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The sync number: the original server sends a new one after the player's own portal move and own mount or dismount, before a cut
// scene shows the interface again, and in a revive after RevivalConfirm; a UserSync with an older number sent just
// before it is dropped (SyncNumberRules).
public class SyncNumberTests {
    // The map data every field has, as far as the move check asks for it.
    internal static void GiveMap(TestGameSession test) {
        var entities = (MapEntityMetadata) RuntimeHelpers.GetUninitializedObject(typeof(MapEntityMetadata));
        typeof(MapEntityMetadata).GetField("<BoundingBox>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(entities,
            new Prism(new Circle(Vector2.Zero, 100000), -100000, 200000));
        typeof(FieldManager).GetField("<Entities>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(test.Session.Field, entities);
    }

    internal static TestGameSession Start() {
        var test = new TestGameSession();
        test.Start();
        test.Session.State = SessionState.Connected;
        test.Session.Player.Position = Vector3.Zero;
        typeof(Actor<Player>).GetField("<Field>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(test.Session.Player, test.Session.Field);
        FieldInfo tracking = typeof(FieldPlayer).GetField("stateSyncDistanceTracking", BindingFlags.Instance | BindingFlags.NonPublic)!;
        tracking.SetValue(test.Session.Player, System.Activator.CreateInstance(tracking.FieldType));
        // The position checks of a sync, which the test session is made without.
        typeof(ConfigManager).GetField(nameof(ConfigManager.SyncClock))!.SetValue(test.Session.Config, new ClockRate(ClockRate.SyncBoundMs));
        typeof(ConfigManager).GetField(nameof(ConfigManager.MoveLag))!.SetValue(test.Session.Config, new LagBudget());
        foreach (string name in new[] { nameof(FieldPlayer.Moves), nameof(FieldPlayer.Climb), nameof(FieldPlayer.MoveLog), nameof(FieldPlayer.TrophyMoves) }) {
            FieldInfo field = typeof(FieldPlayer).GetField(name)!;
            field.SetValue(test.Session.Player, field.GetValue(test.Session.Player) ?? System.Activator.CreateInstance(field.FieldType));
        }
        // The map's bounds hold the player, so a sync is not taken as a fall.
        GiveMap(test);
        test.TakeSent();
        return test;
    }

    // One walk record at (x, 200, 300) with the given sync number (commonfiles/statesyncobject.cpp:113-145, 222).
    internal static void UserSync(TestGameSession test, byte number, short x) => Sync(new UserSyncHandler(), test, number, x);

    // RideSync is written as UserSync (StateRideeController::vfunc_0, state.cpp:537-562).
    private static void RideSync(TestGameSession test, byte number, short x) => Sync(new RideSyncHandler(), test, number, x);

    private static void Sync(FieldPacketHandler handler, TestGameSession test, byte number, short x) {
        handler.Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(number);
            writer.WriteInt(1000);
            writer.WriteInt(2000);
            writer.WriteByte(1);
            writer.WriteByte((byte) ActorState.Walk);
            writer.WriteByte(0);
            writer.WriteSyncFlagsFirst();
            writer.WriteShort(x);
            writer.WriteShort(200);
            writer.WriteShort(300);
            writer.WriteShort(900);
            writer.WriteByte(9);
            writer.WriteShort(0);
            writer.WriteShort(0);
            writer.WriteShort(0);
            writer.WriteByte(2);
            writer.WriteShort(0);
            writer.WriteShort(0);
            writer.WriteSyncFlagsLast();
            writer.WriteInt(0);
            writer.WriteSyncTick(111);
        }));
    }

    private static Ride NewRide(int ownerId) {
        var metadata = new RideMetadata(1, "", new RideMetadataBasic(RideOnType.Default, 0, 0, 0, false, 0, 1),
            new RideMetadataSpeed(5.25f, 8f, 10f, 3.5f), new Dictionary<BasicAttribute, long>());
        return new Ride(ownerId, metadata, new RideOnAction(1, ownerId));
    }

    private static byte[] Bytes(Maple2.PacketLib.Tools.ByteWriter writer) => writer.Buffer.Take(writer.Length).ToArray();

    [Test]
    public void OwnPortalMove_IsFollowedByANewNumber() {
        TestGameSession test = Start();
        test.Session.Send(PortalPacket.MoveByPortal(test.Session.Player, new Vector3(10, 20, 30), Vector3.Zero));

        var sent = test.TakeSent();
        Assert.That(sent.Select(TestGameSession.Op), Is.EqualTo(new[] { SendOp.UserMoveByPortal, SendOp.SyncNumber }));
        Assert.That(sent[1][2], Is.EqualTo(1));
        Assert.That(test.Session.SyncNumber, Is.EqualTo(1));
    }

    [Test]
    public void StaleUserSyncAfterAPortalMove_IsDroppedAndTheNextFreshOneMoves() {
        TestGameSession test = Start();
        UserSync(test, 0, 100);
        Assert.That(test.Session.Player.Position.X, Is.EqualTo(100).Within(0.01f), "a sync with the login's number moves");

        test.Session.Send(PortalPacket.MoveByPortal(test.Session.Player, new Vector3(10, 20, 30), Vector3.Zero));
        test.Session.Player.Position = new Vector3(10, 20, 55);
        UserSync(test, 0, 400);
        Assert.That(test.Session.Player.Position, Is.EqualTo(new Vector3(10, 20, 55)), "the stale sync is dropped");

        UserSync(test, 1, 500);
        Assert.That(test.Session.Player.Position.X, Is.EqualTo(500).Within(0.01f), "the fresh sync moves");
    }

    [Test]
    public void OwnRideStartAndStop_AreFollowedByANewNumber() {
        TestGameSession test = Start();
        test.Session.Send(RidePacket.Start(NewRide(test.Session.Player.ObjectId)));
        Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.ResponseRide, SendOp.SyncNumber }));

        test.Session.Send(RidePacket.Start(NewRide(test.Session.Player.ObjectId + 1)));
        Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.ResponseRide }), "another player's mount");

        test.Session.Send(RidePacket.Stop(test.Session.Player.ObjectId, new RideOffAction(false)));
        Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.ResponseRide, SendOp.SyncNumber }));

        test.Session.Send(RidePacket.Stop(test.Session.Player.ObjectId + 1, new RideOffAction(false)));
        Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.ResponseRide }), "another player's dismount");
    }

    [Test]
    public void StaleRideSyncAfterAMount_IsDroppedAndTheNextFreshOneMoves() {
        TestGameSession test = Start();
        test.Session.Ride = new RideManager(test.Session);
        test.Session.Ride.Ride = NewRide(test.Session.Player.ObjectId);
        test.Session.Send(RidePacket.Start(test.Session.Ride.Ride));
        Assert.That(test.Session.SyncNumber, Is.EqualTo(1));

        RideSync(test, 0, 400);
        Assert.That(test.Session.Player.Position, Is.EqualTo(Vector3.Zero), "the stale ride sync is dropped");

        RideSync(test, 1, 500);
        Assert.That(test.Session.Player.Position.X, Is.EqualTo(500).Within(0.01f), "the fresh ride sync moves");
    }

    // Numbers sent from several threads at once (a handler and the field's tick) reach the send queue in order:
    // a client given 2 then 1 would echo 1 while the server holds 2, and its syncs would be dropped.
    [Test]
    public void ConcurrentSyncNumbers_AreQueuedInOrder() {
        TestGameSession test = Start();
        const int threads = 8, each = 2000;
        using var start = new Barrier(threads);
        Task[] tasks = Enumerable.Range(0, threads).Select(_ => Task.Factory.StartNew(() => {
            start.SignalAndWait();
            for (int i = 0; i < each; i++) {
                test.Session.SendSyncNumber();
            }
        }, TaskCreationOptions.LongRunning)).ToArray();
        Task.WaitAll(tasks);

        List<byte[]> sent = test.TakeSent();
        Assert.That(sent.Select(packet => (int) packet[2]), Is.EqualTo(Enumerable.Range(1, threads * each).Select(n => n & 0xFF)));
        Assert.That(test.Session.SyncNumber, Is.EqualTo((threads * each) & 0xFF));
    }

    // A packet the closed send queue did not take is not followed by a new number.
    [Test]
    public void APortalMoveThatIsNotQueued_BringsNoNewNumber() {
        TestGameSession test = Start();
        var queue = (System.Collections.Concurrent.BlockingCollection<(byte[] packet, int length)>) typeof(Maple2.Server.Core.Network.Session)
            .GetField("sendQueue", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(test.Session)!;
        queue.CompleteAdding();
        test.Session.Send(PortalPacket.MoveByPortal(test.Session.Player, new Vector3(10, 20, 30), Vector3.Zero));
        Assert.That(test.Session.SyncNumber, Is.EqualTo(0));
    }

    [Test]
    public void CutSceneInterfaceShown_IsPrecededByANewNumber() {
        TestGameSession test = Start();
        test.Session.Send(CinematicPacket.ToggleUi(false));
        Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.SyncNumber, SendOp.Cinematic }));

        test.Session.Send(CinematicPacket.ToggleUi(true));
        Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.Cinematic }));
    }

    [Test]
    public void Rules() {
        const int own = 77;
        var ride = new byte[] { 0x79, 0x00, 0, 77, 0, 0, 0 };
        Assert.Multiple(() => {
            Assert.That(SyncNumberRules.NewAfter(ride, ride.Length, own), Is.True, "own mount");
            ride[2] = 1;
            Assert.That(SyncNumberRules.NewAfter(ride, ride.Length, own), Is.True, "own dismount");
            ride[2] = 2;
            Assert.That(SyncNumberRules.NewAfter(ride, ride.Length, own), Is.False, "ride change");
            byte[] cinematic = Bytes(CinematicPacket.ToggleUi(false));
            Assert.That(SyncNumberRules.NewBefore(cinematic, cinematic.Length), Is.True);
            Assert.That(SyncNumberRules.NewAfter(cinematic, cinematic.Length, own), Is.False);
            Assert.That(SyncNumberRules.Accepts(3, 3, 1000, 900), Is.True);
            Assert.That(SyncNumberRules.Accepts(2, 3, 1000, 900), Is.False);
            Assert.That(SyncNumberRules.Accepts(2, 3, 900 + SyncNumberRules.StaleWindowMs, 900), Is.True, "after the window");
            Assert.That(SyncNumberRules.Accepts(255, 0, 1000, 900), Is.False, "the number wraps");
        });
    }
}
