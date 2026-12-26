using Maple2.Model.Enum;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.Util;

public class RideShareTests {
    [Test]
    public void FreeSeat_IsFirstEmpty() {
        Assert.That(RideShare.Seat(false, false, false, new[] { 5, 0, 0 }), Is.EqualTo(1));
    }

    [Test]
    public void FullMount_HasNoSeat() {
        Assert.That(RideShare.Seat(false, false, false, new[] { 5, 6 }), Is.EqualTo(-1));
    }

    [Test]
    public void SingleSeatMount_HasNoSeat() {
        Assert.That(RideShare.Seat(false, false, false, new int[0]), Is.EqualTo(-1));
    }

    [Test]
    public void DeadJoiner_HasNoSeat() {
        Assert.That(RideShare.Seat(true, false, false, new[] { 0 }), Is.EqualTo(-1));
    }

    [Test]
    public void DeadOwner_HasNoSeat() {
        Assert.That(RideShare.Seat(false, true, false, new[] { 0 }), Is.EqualTo(-1));
    }

    [Test]
    public void OwnerRidingAlone_HasNoSeat() {
        Assert.That(RideShare.Seat(false, false, true, new[] { 0 }), Is.EqualTo(-1));
    }

    [Test]
    public void ClearSeats_ReturnsThePassengers_EmptiesTheSeats() {
        int[] seats = { 0, 7001, 7002 };
        Assert.Multiple(() => {
            Assert.That(RideShare.ClearSeats(seats), Is.EqualTo(new[] { 7001, 7002 }));
            Assert.That(seats, Is.EqualTo(new[] { 0, 0, 0 }));
            Assert.That(RideShare.ClearSeats(new int[0]), Is.Empty);
        });
    }

    [TestCase(RideOnType.Battle, true)]
    [TestCase(RideOnType.Object, true)]
    [TestCase(RideOnType.Default, false)]
    [TestCase(RideOnType.None, false)]
    public void DismountsOnDeath(RideOnType type, bool expected) {
        Assert.That(RideShare.DismountsOnDeath(type), Is.EqualTo(expected));
    }

    // unrideOnHit as bits of the ride type: KMS2 knocks a mount item's owner off on a hit of a monster attack of 1.
    [TestCase(1, RideOnType.Default, true, true, true)]
    [TestCase(5, RideOnType.Default, true, true, true)]
    [TestCase(1, RideOnType.Battle, true, true, false)]
    [TestCase(1, RideOnType.Object, true, true, false)]
    [TestCase(2, RideOnType.Battle, true, true, true)]
    [TestCase(5, RideOnType.Object, true, true, true)]
    [TestCase(2, RideOnType.Default, true, true, false)]
    [TestCase(0, RideOnType.Default, true, true, false)]
    // A passenger stays on (its ride is the owner's), and a hit that takes no health knocks no one off.
    [TestCase(1, RideOnType.Default, false, true, false)]
    [TestCase(1, RideOnType.Default, true, false, false)]
    [TestCase(7, RideOnType.None, true, true, false)]
    public void DismountsOnHit(int unrideOnHit, RideOnType type, bool owner, bool healthTaken, bool expected) {
        Assert.That(RideShare.DismountsOnHit(unrideOnHit, type, owner, healthTaken), Is.EqualTo(expected));
    }

    [TestCase(RideOnType.Default, RideOffType.Default, true)]
    [TestCase(RideOnType.Default, RideOffType.TakeLr, true)]
    [TestCase(RideOnType.Battle, RideOffType.Default, false)]
    [TestCase(RideOnType.Battle, RideOffType.TakeLr, false)]
    [TestCase(RideOnType.Object, RideOffType.AutoClimb, false)]
    [TestCase(RideOnType.Battle, RideOffType.UnRideSkill, false)]
    [TestCase(RideOnType.Battle, RideOffType.RidingUi, true)]
    [TestCase(RideOnType.Battle, RideOffType.DisableField, true)]
    [TestCase(RideOnType.Object, RideOffType.Dead, true)]
    [TestCase(RideOnType.Object, RideOffType.AdditionalEffect, true)]
    [TestCase(RideOnType.Battle, RideOffType.Groggy, true)]
    [TestCase(RideOnType.Object, RideOffType.HideAndSeek, true)]
    public void MayRideOff(RideOnType dataType, RideOffType type, bool expected) {
        Assert.That(RideShare.MayRideOff(dataType, type), Is.EqualTo(expected));
    }

    // The get-off button's request, by the ride's enableRideOffUI (SendRequestRideMode1); null: data from before it was read.
    [TestCase(RideOnType.Default, RideOffType.RidingUi, false, false)]
    [TestCase(RideOnType.Battle, RideOffType.RidingUi, false, false)]
    [TestCase(RideOnType.Object, RideOffType.RidingUi, false, false)]
    [TestCase(RideOnType.Default, RideOffType.RidingUi, true, true)]
    [TestCase(RideOnType.Battle, RideOffType.RidingUi, true, true)]
    [TestCase(RideOnType.Battle, RideOffType.RidingUi, null, true)]
    [TestCase(RideOnType.Default, RideOffType.Default, false, true)]
    [TestCase(RideOnType.Battle, RideOffType.Groggy, false, true)]
    public void MayRideOff_TheButtonOnlyWhereTheRideHasIt(RideOnType dataType, RideOffType type, bool? rideOffUi, bool expected) {
        Assert.That(RideShare.MayRideOff(dataType, type, rideOffUi), Is.EqualTo(expected));
    }

    // The ride-off button of a battle mount with enableRideOffUI: RidingUI with arg 0, as the client sends it
    // (new RideOffActionRidingUI(0)), and DisableField the same.
    [TestCase(RideOffType.RidingUi)]
    [TestCase(RideOffType.DisableField)]
    public void BattleMountRidesOffWithArgZero(RideOffType type) {
        var writer = new Maple2.PacketLib.Tools.ByteWriter();
        writer.WriteByte((byte) type);
        writer.WriteByte(0);
        Maple2.Model.Game.RideOffAction action = Maple2.Model.Game.RideOffAction.Read(new Maple2.PacketLib.Tools.ByteReader(writer.Buffer[..writer.Length], 0));
        Assert.Multiple(() => {
            Assert.That(action.Type, Is.EqualTo(type));
            Assert.That(action.Forced, Is.False);
            Assert.That(RideShare.MayRideOff(RideOnType.Battle, action.Type), Is.True);
        });
    }

    [TestCase(true, false, true)]
    [TestCase(true, true, false)]
    [TestCase(false, false, false)]
    public void DismountsOnEnter(bool riding, bool fieldAllowsRide, bool expected) {
        Assert.That(RideShare.DismountsOnEnter(riding, fieldAllowsRide), Is.EqualTo(expected));
    }

    [TestCase(true, 15L, 15)]
    [TestCase(false, 15L, 0)]
    [TestCase(true, 0L, 0)]
    public void DashStamina(bool owner, long runXStamina, int expected) {
        Assert.That(RideShare.DashStamina(owner, runXStamina), Is.EqualTo(expected));
    }

    [Test]
    public void Start_Allowed() {
        Assert.That(RideShare.CanStart(dead: false, fieldAllowsRide: true, riding: false), Is.True);
    }

    [Test]
    public void Start_DeadPlayer_IsRefused() {
        Assert.That(RideShare.CanStart(dead: true, fieldAllowsRide: true, riding: false), Is.False);
    }

    [Test]
    public void Start_FieldWithoutRides_IsRefused() {
        Assert.That(RideShare.CanStart(dead: false, fieldAllowsRide: false, riding: false), Is.False);
    }

    [Test]
    public void Start_AlreadyRiding_IsRefused() {
        Assert.That(RideShare.CanStart(dead: false, fieldAllowsRide: true, riding: true), Is.False);
    }

    [Test]
    public void Change_OwnerOfAMountItemRide() {
        Assert.That(RideShare.CanChange(owner: true, RideOnType.Default), Is.True);
    }

    [Test]
    public void Change_Passenger_IsRefused() {
        Assert.That(RideShare.CanChange(owner: false, RideOnType.Default), Is.False);
    }

    [Test]
    public void Change_BattleOrObjectMount_IsRefused() {
        Assert.That(RideShare.CanChange(owner: true, RideOnType.Battle), Is.False);
        Assert.That(RideShare.CanChange(owner: true, RideOnType.Object), Is.False);
    }

    // RideShareAuthority on (MyPC::FUN_1415279d0): the joiner boards only a friend's, a party member's or a
    // guildmate's mount.
    [Test]
    public void AStranger_IsRefused() {
        Assert.Multiple(() => {
            Assert.That(RideShare.MayBoard(false, false, 0, 0), Is.False);
            Assert.That(RideShare.MayBoard(false, false, 7, 8), Is.False);
        });
    }

    [Test]
    public void AFriendPartyMemberOrGuildmate_Boards() {
        Assert.Multiple(() => {
            Assert.That(RideShare.MayBoard(true, false, 0, 0), Is.True);
            Assert.That(RideShare.MayBoard(false, true, 0, 0), Is.True);
            Assert.That(RideShare.MayBoard(false, false, 7, 7), Is.True);
        });
    }
}
