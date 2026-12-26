using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Tests.Game;
using Maple2.Server.Tests.Game.PacketHandlers;
using Ms2.Net;
using Ms2.Net.Packets;
using Ms2.Net.Wire;
using ReadRideOff = Ms2.Net.Packets.RideOffAction;
using ServerRideOff = Maple2.Model.Game.RideOffAction;
using ServerRideOn = Maple2.Model.Game.RideOnAction;

namespace Maple2.Server.Tests.Global;

// Mounts, stat points, character abilities, picked up drops and the revival countdown.
public partial class ClientReaderTests {
    private static ResponseRide Ride(Maple2.PacketLib.Tools.ByteWriter packet, int self = 0) {
        ByteReader reader = Wire(packet, Inbound.ResponseRide);
        ResponseRide read = ResponseRide.Read(reader, self, Client);
        AtEnd(reader);
        return read;
    }

    private static Ride Mount(ServerRideOn action) => new(77, new RideMetadata(action.RideId, "",
        new RideMetadataBasic(action.Type, 0, 0, 0, false, 0, 0), new RideMetadataSpeed(1, 1, 1, 1), new Dictionary<BasicAttribute, long>()), action);

    [Test]
    public void GettingOnAMount() {
        ResponseRide item = Ride(RidePacket.Start(Mount(new RideOnActionDefault(50600001, 88, Gear()))));
        Assert.That((item.Mode, item.ObjectId, item.RideOn.RideId, item.RideOn.ObjectId, item.RideOn.ItemId, item.RideOn.ItemUid),
            Is.EqualTo(((byte) 0, 77, 50600001, 88, GearId, 8001L)));

        ResponseRide battle = Ride(RidePacket.Start(Mount(new RideOnActionBattle(50600002, 88, 80000227, 3))));
        Assert.That((battle.RideOn.Type, battle.RideOn.RideId, battle.RideOn.Extra, battle.RideOn.ExtraShort),
            Is.EqualTo(((byte) RideOnType.Battle, 50600002, 80000227, (short) 3)));

        ResponseRide thing = Ride(RidePacket.Start(Mount(new RideOnActionObject(50600003, 88))));
        Assert.That((thing.RideOn.Type, thing.RideOn.RideId, thing.RideOn.ObjectId), Is.EqualTo(((byte) RideOnType.Object, 50600003, 88)));
    }

    [Test]
    public void SharedMounts() {
        ResponseRide change = Ride(RidePacket.Change(77, 50600004, 8001), self: 77);
        Assert.That((change.Mode, change.ObjectId, change.RideeId, change.ItemUid), Is.EqualTo(((byte) 2, 77, 50600004, 8001L)));
        ResponseRide join = Ride(RidePacket.Join(77, 78, 2));
        Assert.That((join.Mode, join.ObjectId, join.RiderId, join.Seat), Is.EqualTo(((byte) 3, 77, 78, (byte) 2)));
        ResponseRide leave = Ride(RidePacket.Leave(77, 78));
        Assert.That((leave.Mode, leave.ObjectId, leave.RiderId), Is.EqualTo(((byte) 4, 77, 78)));
        ResponseRide shared = Ride(RidePacket.ChangeShared(77));
        Assert.That((shared.Mode, shared.ObjectId), Is.EqualTo(((byte) 5, 77)));
    }

    // Each reason to get off: the client's request, read by the server, sent on to the others and read there.
    [Test]
    public void GettingOffAMount() {
        foreach ((IOutPacket request, RideOffType type, Type? body) in new (IOutPacket, RideOffType, Type?)[] {
                     (new RideOffRequest(), RideOffType.Default, typeof(ReadRideOff)),
                     (new RideOffTaxiRequest(2000023), RideOffType.Taxi, typeof(RideOffTaxi)),
                     (new RideOffCashCallRequest(2000023, 2, 8001), RideOffType.CashCall, typeof(RideOffCashCall)),
                     (new RideOffRecallRequest(9002), RideOffType.Recall, typeof(RideOffRecall)),
                     (new RideOffSummonPetOnRequest(8002), RideOffType.SummonPetOn, typeof(RideOffSummonPetOn)),
                     (new RideOffSummonPetTransferRequest(8002), RideOffType.SummonPetTransfer, typeof(RideOffSummonPetTransfer)),
                     (new RideOffAutoInteractionRequest(5, 3, 11), RideOffType.AutoInteraction, typeof(RideOffAutoInteraction)),
                 }) {
            ByteReader reader = Request(request, RecvOp.RequestRide);
            Assert.That(reader.ReadByte(), Is.EqualTo(1), type.ToString());
            byte[] sent = reader.ReadBytes(reader.Available);
            ServerRideOff action = ServerRideOff.Read(new Maple2.PacketLib.Tools.ByteReader(sent));
            Assert.That((action.Type, action.Valid), Is.EqualTo((type, true)));
            var echo = new Maple2.PacketLib.Tools.ByteWriter();
            action.WriteTo(echo);
            Assert.That(echo.ToArray(), Is.EqualTo(sent), type.ToString());

            ResponseRide read = Ride(RidePacket.Stop(77, action));
            Assert.That((read.Mode, read.ObjectId, read.RideOff.Type), Is.EqualTo(((byte) 1, 77, (byte) type)));
            Assert.That(read.RideOff, Is.TypeOf(body!), type.ToString());
        }
    }

    [Test]
    public void SeatRequests() {
        ByteReader change = Request(new RideAlongRequest(50600004, 8001), RecvOp.RequestRide);
        Assert.That((change.ReadByte(), change.ReadInt(), change.ReadLong()), Is.EqualTo(((byte) 2, 50600004, 8001L)));
        AtEnd(change);
        ByteReader join = Request(new RideBoardRequest(77), RecvOp.RequestRide);
        Assert.That((join.ReadByte(), join.ReadInt()), Is.EqualTo(((byte) 3, 77)));
        AtEnd(join);
        ByteReader leave = Request(new RideLeaveRequest(), RecvOp.RequestRide);
        Assert.That(leave.ReadByte(), Is.EqualTo(4));
        AtEnd(leave);
    }

    [Test]
    public void StatPoints() {
        var points = new StatAttributes(new Dictionary<string, int> { ["StatPointLimit_str"] = 100, ["StatPointLimit_cap"] = 60 });
        points.Sources[AttributePointSource.Trophy] = 4;
        points.Sources[AttributePointSource.Quest] = 9;
        points.Allocation[BasicAttribute.Strength] = 6;

        ByteReader sources = Wire(AttributePointPacket.Sources(points), Inbound.AttributePoint);
        var extra = (AttributePointMessage.Extra) AttributePointMessage.Read(sources);
        AtEnd(sources);
        Assert.That(extra.Total, Is.EqualTo(points.TotalPoints));
        Assert.That(extra.Values, Does.Contain((1, 4u)).And.Contain((2, 9u)));

        ByteReader allocation = Wire(AttributePointPacket.Allocation(points), Inbound.AttributePoint);
        var spent = (AttributePointMessage.Stats) AttributePointMessage.Read(allocation);
        AtEnd(allocation);
        Assert.That(spent.Points.Where(point => point.Points != 0), Is.EqualTo(new[] { ((byte) 0, 6) }));
    }

    // One packet is one point; the client sends no amount.
    [Test]
    public void StatPointRequests() {
        ByteReader add = Request(new AttributePointAddRequest(0, 1), RecvOp.AttributePoint);
        Assert.That((add.ReadByte(), add.ReadByte()), Is.EqualTo(((byte) 2, (byte) 0)));
        AtEnd(add);
        ByteReader reset = Request(new AttributePointResetRequest(), RecvOp.AttributePoint);
        Assert.That(reset.ReadByte(), Is.EqualTo(3));
        AtEnd(reset);
    }

    [Test]
    public void CharacterAbilities() {
        ByteReader load = Wire(CharacterAbilityPacket.Load([11, 12], 1_700_000_000, 3), Inbound.CharacterAbility);
        var loaded = (CharacterAbilityMessage.Loaded) CharacterAbilityMessage.Read(load);
        AtEnd(load);
        Assert.That((loaded.ResetTime, loaded.Points), Is.EqualTo((1_700_000_000L, 3)));
        Assert.That(loaded.Ids, Is.EqualTo(new[] { 11, 12 }));
        ByteReader learn = Wire(CharacterAbilityPacket.Learn(12), Inbound.CharacterAbility);
        Assert.That(CharacterAbilityMessage.Read(learn), Is.EqualTo(new CharacterAbilityMessage.Learned(12)));
        AtEnd(learn);

        ByteReader request = Request(new CharacterAbilityLearnRequest(12), RecvOp.CharacterAbility);
        Assert.That((request.ReadByte(), request.ReadInt()), Is.EqualTo(((byte) 2, 12)));
        AtEnd(request);
        ByteReader reset = Request(new CharacterAbilityResetRequest(), RecvOp.CharacterAbility);
        Assert.That(reset.ReadByte(), Is.EqualTo(1));
        AtEnd(reset);
    }

    [Test]
    public void PickedUpDrops() {
        FieldPlayer player = Fighter();
        FieldPickupItem Read(Maple2.PacketLib.Tools.ByteWriter packet, bool meso = false, bool stamina = false) {
            ByteReader reader = Wire(packet, Inbound.FieldPickupItem);
            FieldPickupItem read = FieldPickupItem.Read(reader, _ => (true, meso, stamina));
            AtEnd(reader);
            return read;
        }
        FieldPickupItem item = Read(ItemPickupPacket.PickupItem(55, player));
        Assert.That((item.Picked, item.ObjectId, item.PickerId), Is.EqualTo((true, 55, player.ObjectId)));
        Assert.That(Read(ItemPickupPacket.PickupMeso(55, player, 5_000_000_000), meso: true).Meso, Is.EqualTo(5_000_000_000));
        Assert.That(Read(ItemPickupPacket.PickupStamina(55, player, 30), stamina: true).Ep, Is.EqualTo(30u));
        FieldPickupItem refused = Read(ItemPickupPacket.Refuse(55));
        Assert.That((refused.Picked, refused.ObjectId, refused.Mode), Is.EqualTo((false, 55, 1)));
    }

    [Test]
    public void TombstoneAndCountdown() {
        var test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000023));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { hitPerDeadCount = 5, maxDeadCount = 1 });
        FieldPlayer player = test.Session.Player;
        ByteReader reader = Wire(RevivalPacket.Tombstone(new Tombstone(player, 1)), Inbound.Tombstone);
        TombstoneUpdate read = TombstoneUpdate.Read(reader);
        AtEnd(reader);
        Assert.That(read, Is.EqualTo(new TombstoneUpdate(player.ObjectId, 5, 5, 0, false)));

        ByteReader countdown = Wire(AutoRevivePacket.Countdown(30_000), Inbound.AutoRevive);
        Assert.That(AutoRevive.Read(countdown).DurationMs, Is.EqualTo(30_000));
        AtEnd(countdown);
    }

    [Test]
    public void DeathRequests() {
        ByteReader safe = Request(new RevivalRequest(0), RecvOp.Revival);
        Assert.That(safe.ReadByte(), Is.Zero);
        AtEnd(safe);
        ByteReader here = Request(new RevivalRequest(1, true), RecvOp.Revival);
        Assert.That((here.ReadByte(), here.ReadBool()), Is.EqualTo(((byte) 1, true)));
        AtEnd(here);
        ByteReader pet = Request(new PetRevivalRequest(66), RecvOp.Revival);
        Assert.That((pet.ReadByte(), pet.ReadInt()), Is.EqualTo(((byte) 3, 66)));
        AtEnd(pet);
        TestGameSession test = SyncNumberTests.Start();
        test.EnterMap(TestGameSession.Map(2000023));
        ByteReader hit = Request(new TombstoneRequest(123_456, 1), RecvOp.Tombstone);
        new TombstoneHandler().Handle(test.Session, hit);
        AtEnd(hit);
    }
}
