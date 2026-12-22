using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// The ride manager's own paths: swapping the mount item (mode 2) ends the old ride and tells the field, entering a
// field that forbids rides ends the ride with the rider alone told, and a leave keeps an owner's ride but ends a
// passenger's seat.
public class RideManagerTests {
    private TestGameSession test = null!;
    private GameSession session => test.Session;

    private static readonly RideMetadata Duck = new(21000021, "", new RideMetadataBasic(RideOnType.Default, 0, 0, 0, false, 0, 2),
        new RideMetadataSpeed(0, 0, 0, 0), new Dictionary<BasicAttribute, long>());

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        session.Ride = new RideManager(session);
        const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(ConfigManager).GetField("session", any)!.SetValue(session.Config, session);
        typeof(ConfigManager).GetField("keyBinds", any)!.SetValue(session.Config, new Dictionary<int, KeyBind>());
        test.TakeSent();
    }

    private void Ride(int ownerId) {
        Item item = test.Store(TestGameSession.Metadata(50600001));
        session.Ride.Ride = new Ride(ownerId, Duck, new RideOnActionDefault(Duck.Id, 1, item));
    }

    [Test]
    public void Change_WithoutARide_IsRefused() {
        Assert.That(session.Ride.Change(Duck.Id, 1), Is.False);
        Assert.That(test.TakeSent(), Is.Empty);
    }

    [Test]
    public void Change_ByAPassenger_IsRefused() {
        Ride(session.Player.ObjectId + 1);
        Assert.That(session.Ride.Change(Duck.Id, 1), Is.False);
        Assert.That(session.Ride.Ride, Is.Not.Null);
    }

    [Test]
    public void Change_ByTheOwner_EndsTheRideAndTellsTheField() {
        Ride(session.Player.ObjectId);
        Assert.That(session.Ride.Change(Duck.Id, 1), Is.True);
        Assert.That(session.Ride.Ride, Is.Null);
        Assert.That(test.TakeSent(), Is.Not.Empty);
    }

    [Test]
    public void LeavingTheField_KeepsAnOwnersRide() {
        Ride(session.Player.ObjectId);
        session.Ride.LeaveField(session.Field!);
        Assert.That(session.Ride.Ride, Is.Not.Null);
    }

    [Test]
    public void LeavingTheField_FreesAPassengersSeat() {
        Ride(session.Player.ObjectId + 1);
        Ride ride = session.Ride.Ride!;
        ride.Passengers[0] = session.Player.ObjectId;
        session.Ride.LeaveField(session.Field!);
        Assert.That(session.Ride.Ride, Is.Null);
        Assert.That(ride.Passengers[0], Is.Zero);
        Assert.That(test.TakeSent(), Is.Not.Empty);
    }

    // A passenger that is taken off (Hide and Seek turns it into an object) only leaves its seat: the ride is its
    // owner's, so the field is told of a leave and not of the ride's end.
    [Test]
    public void DismountOfAPassenger_FreesItsSeatOnly() {
        int owner = session.Player.ObjectId + 1;
        Ride(owner);
        Ride ride = session.Ride.Ride!;
        ride.Passengers[0] = session.Player.ObjectId;

        session.Ride.Dismount(RideOffType.HideAndSeek);

        Assert.That(session.Ride.Ride, Is.Null);
        Assert.That(ride.Passengers[0], Is.Zero);
        Assert.That(test.TakeSent().Select(packet => Convert.ToHexString(packet)),
            Is.EqualTo(new[] { Convert.ToHexString(RidePacket.Leave(owner, session.Player.ObjectId).ToArray()) }));
    }

    // A stats rebuild asked for on a battle ride is left for the ride's end: for a passenger that is when it gets off.
    [TestCase(false)]
    [TestCase(true)]
    public void APassengersDeferredStats_AreRebuiltWhenItGetsOff(bool ownRequest) {
        typeof(StatsManager).GetProperty(nameof(StatsManager.Actor))!.SetValue(session.Stats, session.Player);
        var metadata = new RideMetadata(99910380, "", new RideMetadataBasic(RideOnType.Battle, 0, 0, 0, false, 0, 2),
            new RideMetadataSpeed(1, 1, 1, 1), new Dictionary<BasicAttribute, long>());
        var ride = new Ride(session.Player.ObjectId + 1, metadata, new RideOnActionBattle(metadata.Id, 1, 0, 1));
        ride.Passengers[0] = session.Player.ObjectId;
        session.Ride.Ride = ride;
        session.Stats.Refresh();
        Assert.That(session.Stats.RefreshDeferred, Is.True);
        // The rebuild itself needs the game's tables; as one asked for inside another it is only noted.
        FieldInfo Field(string name) => typeof(StatsManager).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
        Field("rebuilding").SetValue(session.Stats, true);

        if (ownRequest) {
            typeof(RideHandler).GetMethod("HandleLeave", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(new RideHandler { RideMetadata = null! }, [session]);
        } else {
            session.Ride.Dismount(RideOffType.HideAndSeek);
        }

        Assert.That(session.Ride.Ride, Is.Null);
        Assert.That(session.Stats.RefreshDeferred, Is.False);
        Assert.That(Field("rebuildAgain").GetValue(session.Stats), Is.True);
    }

    [Test]
    public void EnteringAFieldThatForbidsRides_EndsTheRideForTheRiderAlone() {
        Ride(session.Player.ObjectId);
        MapMetadata map = TestGameSession.Map(2000002) with {
            Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, false, true),
        };
        test.EnterMap(map);
        session.Ride.Ride = null;
        Ride(session.Player.ObjectId);
        test.TakeSent();

        session.Ride.EnterField(session.Field!);
        Assert.That(session.Ride.Ride, Is.Null);
        Assert.That(test.TakeSent(), Is.Not.Empty);
    }

    [Test]
    public void DashStamina_WithoutARide_TakesNothing() {
        session.Ride.ConsumeDashStamina();
        Assert.That(test.TakeSent(), Is.Empty);
    }

    // A ride whose dash takes 15 stamina (runXConsumeEp), the owner's or a passenger's, on a field whose <ui> has
    // useEPSkill as given.
    private Stat DashRide(bool fieldUsesEp, bool owner = true) {
        MapMetadata map = TestGameSession.Map(2000003) with {
            Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, fieldUsesEp, true, true),
        };
        test.EnterMap(map);
        // What a stamina use reads from the player: its field and its refill clock.
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        typeof(Actor<Player>).GetField("<Field>k__BackingField", any)!.SetValue(session.Player, session.Field);
        typeof(FieldPlayer).GetField("regenClock", any)!.SetValue(session.Player, new RegenClock());
        session.Ride = new RideManager(session);
        RideMetadata dasher = Duck with { Basic = Duck.Basic with { RunXStamina = 15 } };
        Item item = test.Store(TestGameSession.Metadata(50600001));
        session.Ride.Ride = new Ride(owner ? session.Player.ObjectId : session.Player.ObjectId + 1, dasher, new RideOnActionDefault(dasher.Id, 1, item));
        Stat stamina = session.Player.Stats.Values[BasicAttribute.Stamina];
        (stamina.Total, stamina.Current) = (120, 120);
        test.TakeSent();
        return stamina;
    }

    // KMS2 takes the ride's runXConsumeEp from stamina at each dash (a 15 ride: 120, 105, 90, 75).
    [Test]
    public void DashStamina_OnAFieldWithEpSkills_TakesTheRidesCost() {
        Stat stamina = DashRide(fieldUsesEp: true);
        session.Ride.ConsumeDashStamina();
        Assert.That(stamina.Current, Is.EqualTo(105));
        session.Ride.ConsumeDashStamina();
        Assert.That(stamina.Current, Is.EqualTo(90));
        Assert.That(test.TakeSentOps().Count(op => op == SendOp.Stat), Is.EqualTo(2));
    }

    // The client runs the stamina branch of a dash only on a field with useEPSkill (Ridee::UpdateRunEffects,
    // ridee.cpp:756-770), so a field without it takes none.
    [Test]
    public void DashStamina_OnAFieldWithoutEpSkills_TakesNothing() {
        Stat stamina = DashRide(fieldUsesEp: false);
        session.Ride.ConsumeDashStamina();
        Assert.That(stamina.Current, Is.EqualTo(120));
        Assert.That(test.TakeSentOps(), Does.Not.Contain(SendOp.Stat));
    }

    [Test]
    public void DashStamina_ByAPassenger_TakesNothing() {
        Stat stamina = DashRide(fieldUsesEp: true, owner: false);
        session.Ride.ConsumeDashStamina();
        Assert.That(stamina.Current, Is.EqualTo(120));
    }
}
