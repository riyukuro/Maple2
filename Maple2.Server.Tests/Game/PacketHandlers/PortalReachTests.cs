using System;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Core.Packets;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// A portal use (RequestMoveField 0) is refused with no answer unless the character is in the portal's box: the client
// uses only a portal whose box holds it (PortalAction::vfunc_1, actionkeyobject.cpp:860). The server took any portal
// of the field from anywhere. The portal and its target field are made up.
public class PortalReachTests : TriggerTestBase {
    private FieldPortal portal = null!;

    // The character's held state and the portal's kind for StartWithPortal; each test starts standing at a key portal.
    private ActorState heldState;
    private PortalActionType portalKind;
    // The character is dead when it uses the portal.
    private bool dead;

    [SetUp]
    public void StartStandingAtAKeyPortal() {
        heldState = ActorState.Idle;
        portalKind = PortalActionType.Interact;
        dead = false;
    }

    private FieldManager StartWithPortal(Vector3 player, ActorState state, PortalActionType actionType) {
        heldState = state;
        portalKind = actionType;
        return StartWithPortal(player);
    }

    private FieldManager StartWithPortal(Vector3 player, Vector3? stoodAt = null, string password = "1234", bool storage = false) {
        Start();
        if (storage) {
            typeof(FieldManager).GetField("<MapMetadata>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Field, test.MapMetadata);
        }
        FieldInfo portals = typeof(FieldManager).GetField("fieldPortals", BindingFlags.Instance | BindingFlags.NonPublic)!;
        portals.SetValue(Field, System.Activator.CreateInstance(portals.FieldType));
        // The portal is locked, so a use that gets past the box check is answered with the password notice.
        portal = Field.SpawnPortal(new Portal(2, 2000901, 1, PortalType.Field, portalKind, new Vector3(1000, 0, 0),
            Vector3.Zero, new Vector3(100, 100, 100), 0, 0, true, true, true));
        portal.Password = password;
        if (stoodAt is { } at) {
            test.Session.Player.Position = at;
            portal.Update(Field.FieldTick);
        }
        test.Session.Player.Position = player;
        test.Session.Player.State = heldState;
        if (dead) {
            typeof(FieldPlayer).GetField("isDead", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(test.Session.Player, true);
        }
        test.TakeSent();
        UsePortal();
        return Field;
    }

    // The client's use of portal 2 (RequestMoveField 0).
    private void UsePortal() {
        FieldManager field = Field;
        new MoveFieldHandler().Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(0);
            writer.WriteInt(field.MapId);
            writer.WriteInt(2);
            writer.WriteInt(0);
            writer.WriteInt(0);
            writer.WriteUnicodeString("");
            writer.WriteUnicodeString("");
        }));
    }

    [Test]
    public void APortalFarAway_IsRefusedWithNoAnswer() {
        FieldManager field = StartWithPortal(Vector3.Zero);
        Assert.Multiple(() => {
            Assert.That(test.TakeSent(), Is.Empty);
            Assert.That(test.Session.Field, Is.SameAs(field));
        });
    }

    // A dead character uses no portal (a move revives at full health, past the revival's price).
    [Test]
    public void APortalAtADeadPlayer_IsRefusedWithNoAnswer() {
        dead = true;
        FieldManager field = StartWithPortal(new Vector3(1020, 0, 0));
        Assert.Multiple(() => {
            Assert.That(test.TakeSent(), Is.Empty);
            Assert.That(test.Session.Field, Is.SameAs(field));
        });
    }

    [Test]
    public void APortalAtThePlayer_IsUsed() {
        FieldManager field = StartWithPortal(new Vector3(1020, 0, 0));
        byte[] notice = NoticePacket.Message(StringCode.s_home_password_mismatch, NoticePacket.Flags.Alert).ToArray();
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(notice) }));
    }

    // A password portal asks first and the client sends the use when the box is answered, without testing the box
    // again (actionkeyobject.cpp:1141-1160): a player who stood in its box and walked off while answering may use it.
    [Test]
    public void AnAnsweredPortal_IsUsedAfterWalkingOff() {
        StartWithPortal(Vector3.Zero, stoodAt: new Vector3(1020, 0, 0));
        byte[] notice = NoticePacket.Message(StringCode.s_home_password_mismatch, NoticePacket.Flags.Alert).ToArray();
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(notice) }));
    }

    // A portal to a map with no metadata (KR 2000132's 23120, 3000043's 11): no move and no answer. The client refuses a
    // map its own data lacks and sends nothing (PortalAction::FUN_140956370), so this use is one sent anyway. The error
    // answer showed "An unknown error has occurred while moving the server. Code=255".
    [Test]
    public void APortalToNoMap_IsRefusedWithNoAnswer() {
        FieldManager field = StartWithPortal(new Vector3(1020, 0, 0), password: "", storage: true);
        Assert.Multiple(() => {
            Assert.That(test.TakeSent(), Is.Empty);
            Assert.That(test.Session.Field, Is.SameAs(field));
        });
    }

    // A portal that does not ask is not let through by an earlier stand in its box.
    [Test]
    public void APortalThatDoesNotAsk_StaysRefusedAfterWalkingOff() {
        FieldManager field = StartWithPortal(Vector3.Zero, stoodAt: new Vector3(1020, 0, 0), password: "");
        Assert.Multiple(() => {
            Assert.That(portal.AsksFirst, Is.False);
            Assert.That(test.Session.Player.AskedPortalId, Is.Zero);
            Assert.That(test.TakeSent(), Is.Empty);
            Assert.That(test.Session.Field, Is.SameAs(field));
        });
    }

    // A pit's catch box lies far under the floor and the client uses it while it falls (GitHub issue #33): the server
    // still holds the spot where the fall began, above the box. A falling or jumping character counts for a box right
    // under it when it is a touch portal; a character standing there does not, neither does a falling one beside the box,
    // and a portal entered by key keeps the box rule.
    [TestCase(ActorState.Fall)]
    [TestCase(ActorState.Jump)]
    [TestCase(ActorState.JumpTo)]
    public void ATouchPortalUnderAFallingPlayer_IsUsed(ActorState state) {
        StartWithPortal(new Vector3(1020, 0, 900), state, PortalActionType.Touch);
        byte[] notice = NoticePacket.Message(StringCode.s_home_password_mismatch, NoticePacket.Flags.Alert).ToArray();
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(notice) }));
    }

    [TestCase(ActorState.Idle, 1020, PortalActionType.Touch)]
    [TestCase(ActorState.Walk, 1020, PortalActionType.Touch)]
    [TestCase(ActorState.Fall, 1300, PortalActionType.Touch)]
    [TestCase(ActorState.Fall, 1020, PortalActionType.Interact)]
    [TestCase(ActorState.Jump, 1020, PortalActionType.Interact)]
    public void APortalUnderAStandingPlayerBesideAFallingOneOrByKey_IsRefused(ActorState state, float x, PortalActionType actionType) {
        FieldManager field = StartWithPortal(new Vector3(x, 0, 900), state, actionType);
        Assert.Multiple(() => {
            Assert.That(test.TakeSent(), Is.Empty);
            Assert.That(test.Session.Field, Is.SameAs(field));
        });
    }

    // The footprint is turned and grown like the box; the box's bottom (less the slack) still bounds it from below.
    [Test]
    public void FallsInto_TakesTheFootprintAndAnyHeightAboveTheBottom() {
        Vector3 size = new(400, 100, 100);
        Assert.Multiple(() => {
            Assert.That(PortalRules.FallsInto(new Vector3(340, 0, 5000), Vector3.Zero, Vector3.Zero, size, Vector3.Zero, 150), Is.True);
            Assert.That(PortalRules.FallsInto(new Vector3(0, 340, 5000), Vector3.Zero, Vector3.Zero, size, Vector3.Zero, 150), Is.False);
            Assert.That(PortalRules.FallsInto(new Vector3(0, 340, 5000), Vector3.Zero, new Vector3(0, 0, 90), size, Vector3.Zero, 150), Is.True);
            Assert.That(PortalRules.FallsInto(new Vector3(0, 0, -200), Vector3.Zero, Vector3.Zero, size, Vector3.Zero, 150), Is.True);
            Assert.That(PortalRules.FallsInto(new Vector3(0, 0, -201), Vector3.Zero, Vector3.Zero, size, Vector3.Zero, 150), Is.False);
            Assert.That(PortalRules.FallsInto(new Vector3(1000, 0, 5000), Vector3.Zero, Vector3.Zero, size, new Vector3(1000, 0, 0), 150), Is.True);
            Assert.That(PortalRules.Airborne(ActorState.Fall) && PortalRules.Airborne(ActorState.Jump) && PortalRules.Airborne(ActorState.JumpTo), Is.True);
            Assert.That(PortalRules.Airborne(ActorState.Idle) || PortalRules.Airborne(ActorState.Land), Is.False);
        });
    }

    // The box is half the size each way plus the slack, turned by the Z rotation; the offset moves it in world space.
    [Test]
    public void InBox_TurnsByZAndMovesByTheOffset() {
        Vector3 size = new(400, 100, 100);
        Assert.Multiple(() => {
            Assert.That(PortalRules.InBox(new Vector3(340, 0, 0), Vector3.Zero, Vector3.Zero, size, Vector3.Zero, 150), Is.True);
            Assert.That(PortalRules.InBox(new Vector3(0, 340, 0), Vector3.Zero, Vector3.Zero, size, Vector3.Zero, 150), Is.False);
            Assert.That(PortalRules.InBox(new Vector3(0, 340, 0), Vector3.Zero, new Vector3(0, 0, 90), size, Vector3.Zero, 150), Is.True);
            Assert.That(PortalRules.InBox(new Vector3(0, 0, 400), Vector3.Zero, Vector3.Zero, size, Vector3.Zero, 150), Is.False);
            Assert.That(PortalRules.InBox(new Vector3(1000, 0, 0), Vector3.Zero, Vector3.Zero, size, new Vector3(1000, 0, 0), 150), Is.True);
            // A server-made portal has no offset, so the box at the position alone holds too.
            Assert.That(PortalRules.InBox(Vector3.Zero, Vector3.Zero, Vector3.Zero, size, new Vector3(1000, 0, 0), 150), Is.True);
        });
    }

    // A state sync as the client sends it, here with no fall return cube under the player.
    private void Sync(ActorState state, Vector3 position) {
        FieldPlayer player = test.Session.Player;
        typeof(Actor<Maple2.Model.Game.Player>).GetField("<Field>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(player, Field);
        // The field's map box holds the portal and the player (EnsurePlayerPosition reads it on every sync).
        var entities = (MapEntityMetadata) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MapEntityMetadata));
        typeof(MapEntityMetadata).GetField("<BoundingBox>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(entities,
            new Maple2.Tools.Collision.Prism(new Maple2.Tools.Collision.BoundingBox(new Vector2(-3000, 3000), new Vector2(3000, -3000)), -3000, 3000));
        typeof(MapEntityMetadata).GetField("<SafeZones>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(entities, Array.Empty<Ms2SafeZone>());
        typeof(FieldManager).GetField("<Entities>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Field, entities);
        typeof(FieldPlayer).GetProperty("StateSyncTimeTracking", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(player, 1000L);
        FieldInfo distance = typeof(FieldPlayer).GetField("stateSyncDistanceTracking", BindingFlags.Instance | BindingFlags.NonPublic)!;
        if (distance.GetValue(player) == null) {
            distance.SetValue(player, new System.Collections.Generic.Dictionary<ActorState, float>());
        }
        player.OnStateSync(new StateSync { State = state, Position = position, SyncNumber = int.MaxValue });
    }

    private void SetFieldTick(FieldManager field, long tick) =>
        typeof(FieldManager).GetField("<FieldTick>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(field, tick);

    private static readonly Vector3 InTheBox = new(1000, 0, 0);
    private static readonly Vector3 BelowTheBox = new(1000, 0, -400);

    // The client sends a touch portal's use as soon as its own position is in the box; on a ladder its last sync can
    // still be a second of climbing below it. The use waits for the sync that has the player in the box.
    [Test]
    public void AUseAheadOfItsSync_IsUsedByTheNextSyncInTheBox() {
        StartWithPortal(BelowTheBox, ActorState.Ladder, PortalActionType.Touch);
        Assert.That(test.TakeSent(), Is.Empty);
        Sync(ActorState.Ladder, InTheBox);

        byte[] notice = NoticePacket.Message(StringCode.s_home_password_mismatch, NoticePacket.Flags.Alert).ToArray();
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(notice) }));
    }

    // A sync still out of the box keeps the use waiting; the next one in the box uses it, once.
    [Test]
    public void AHeldUse_WaitsOutOfTheBoxAndIsUsedOnce() {
        StartWithPortal(BelowTheBox, ActorState.Ladder, PortalActionType.Touch);
        Sync(ActorState.Ladder, BelowTheBox + new Vector3(0, 0, 100));
        Assert.That(test.TakeSent(), Is.Empty);
        Sync(ActorState.Ladder, InTheBox);
        Assert.That(test.TakeSent(), Has.Count.EqualTo(1));
        Sync(ActorState.Idle, InTheBox);
        Assert.That(test.TakeSent(), Is.Empty);
    }

    // A use whose sync never gets to the box in time is dropped, as before.
    [Test]
    public void AHeldUse_ExpiresAfterItsWindow() {
        FieldManager field = StartWithPortal(BelowTheBox, ActorState.Ladder, PortalActionType.Touch);
        SetFieldTick(field, field.FieldTick + PortalUseHold.WindowMs + 1);
        Sync(ActorState.Ladder, InTheBox);
        Assert.That(test.TakeSent(), Is.Empty);
    }

    // A player who dies before the sync gets there does not go through.
    [Test]
    public void AHeldUse_IsNotUsedByADeadPlayer() {
        StartWithPortal(BelowTheBox, ActorState.Ladder, PortalActionType.Touch);
        typeof(FieldPlayer).GetField("isDead", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(test.Session.Player, true);
        Sync(ActorState.Ladder, InTheBox);
        Assert.That(test.TakeSent(), Is.Empty);
    }

    // A use held on another field (the one the player left) is not used by a sync on this one, and is dropped.
    [Test]
    public void AHeldUse_FromAnotherField_IsDropped() {
        StartWithPortal(BelowTheBox, ActorState.Ladder, PortalActionType.Touch);
        var left = (FieldManager) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(FieldManager));
        test.Session.Player.HeldPortalUse = test.Session.Player.HeldPortalUse! with { Field = left };
        Sync(ActorState.Ladder, InTheBox);
        Assert.That(test.TakeSent(), Is.Empty);
        Assert.That(test.Session.Player.HeldPortalUse, Is.Null);
    }

    // A second use that the server takes in the box replaces the held one: the portal is used once, not again by the
    // next sync in the box.
    [Test]
    public void AUseInTheBox_ClearsTheHeldUse() {
        StartWithPortal(BelowTheBox, ActorState.Ladder, PortalActionType.Touch);
        test.Session.Player.Position = InTheBox;
        UsePortal();
        Assert.That(test.TakeSent(), Has.Count.EqualTo(1));
        Assert.That(test.Session.Player.HeldPortalUse, Is.Null);
        Sync(ActorState.Ladder, InTheBox);
        Assert.That(test.TakeSent(), Is.Empty);
    }
}
