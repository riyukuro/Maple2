using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// Where a player arriving at a touch portal is placed. The client enters a touch portal on contact and skips only the
// portal it used last (PortalAction::vfunc_1, actionkeyobject.cpp:860), so an arrival in the destination's box enters
// it again and goes back. The server placed it on the front axis at FrontOffset (cross map; 0 is the box centre) or at
// FrontOffset or one block (same map), often in the box; it now stands just past the box on that axis, and a spot
// already outside is kept. The portals and fields are made up.
public class PortalArrivalTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Vector3 Box = new(300, 300, 150);

    private FieldPortal StartSameMap(PortalActionType action, float rotation, float frontOffset, Vector3 dimension, Vector3 offset = default) {
        Start();
        test.SetServerTable(new ConstantsTable());
        // The arrival's invincible window reads the player's field.
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, Field);
        FieldInfo portals = typeof(FieldManager).GetField("fieldPortals", Any)!;
        portals.SetValue(Field, Activator.CreateInstance(portals.FieldType));
        Field.SpawnPortal(new Portal(1, Field.MapId, 2, PortalType.Field, PortalActionType.Touch, new Vector3(-3000, 0, 0), Vector3.Zero,
            new Vector3(150, 150, 150), 0, 0, false, false, true));
        FieldPortal destination = Field.SpawnPortal(new Portal(2, Field.MapId, 1, PortalType.Field, action, new Vector3(600, 900, 300),
            new Vector3(0, 0, rotation), dimension, frontOffset, 0, false, false, true, offset));
        test.TakeSent();
        return destination;
    }

    // The position UserMoveByPortal places the player at (the packet adds 25 to z).
    private Vector3 SentArrival() {
        byte[] packet = test.TakeSent().Single(sent => TestGameSession.Op(sent) == SendOp.UserMoveByPortal);
        using var reader = new BinaryReader(new MemoryStream(packet, 2, packet.Length - 2));
        reader.ReadInt32();
        return new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle() - 25);
    }

    // A portal used on the same map: the original server sends UserMoveByPortal with bFlyCamera set, so the camera flies to the arrival.
    [Test]
    public void SameMap_MoveFliesTheCamera() {
        StartSameMap(PortalActionType.Touch, 0, 25, Box);

        Assert.That(Field.UsePortal(test.Session, 1, ""), Is.True);

        byte[] packet = test.TakeSent().Single(sent => TestGameSession.Op(sent) == SendOp.UserMoveByPortal);
        Assert.That(packet, Has.Length.EqualTo(2 + 4 + 12 + 12 + 1));
        Assert.That(packet[^1], Is.EqualTo(1));
    }

    // The original server sends no InvincibleEffect after a portal on the same map (only on a return from a pocket realm).
    [Test]
    public void SameMap_SendsNoInvincibleEffect() {
        StartSameMap(PortalActionType.Touch, 0, 25, Box);

        Assert.That(Field.UsePortal(test.Session, 1, ""), Is.True);

        Assert.That(test.TakeSentOps(), Does.Not.Contain(SendOp.InvincibleEffect));
    }

    // A portal whose target field is -1 leads to a portal of its own field (the client's table exporter writes the
    // portal's field for -1): it moves the player there, as one naming its own map does, and is not a move to map -1.
    [Test]
    public void OwnFieldTarget_MovesOnTheSameMap() {
        StartSameMap(PortalActionType.Touch, 0, 25, Box);
        FieldPortal source = Field.SpawnPortal(new Portal(3, PortalRules.OwnFieldTarget, 2, PortalType.Field, PortalActionType.Touch,
            new Vector3(3000, 0, 0), Vector3.Zero, new Vector3(150, 150, 150), 0, 0, false, false, true));

        Assert.That(source.Value.TargetMapId, Is.EqualTo(Field.MapId));
        Assert.That(Field.UsePortal(test.Session, 3, ""), Is.True);
        Assert.That(test.TakeSentOps(), Does.Contain(SendOp.UserMoveByPortal));
    }

    // The box the client tests: centred on the position moved by the offset.
    private static bool InDestination(Portal portal, Vector3 spot) =>
        PortalRules.InBox(spot, portal.Position + portal.Offset, portal.Rotation, portal.Dimension, Vector3.Zero, 0);

    // FrontOffset 25 in a 300 box: 25 along the axis was in the box; past its far edge now.
    [TestCase(0f)]
    [TestCase(90f)]
    [TestCase(270f)]
    [TestCase(45f)]
    public void SameMap_ArrivalInTheBox_StandsPastItOnTheFrontAxis(float rotation) {
        FieldPortal destination = StartSameMap(PortalActionType.Touch, rotation, 25, Box);
        Vector3 front = Vector3.Normalize(destination.Transform.FrontAxis);

        Assert.That(Field.UsePortal(test.Session, 1, ""), Is.True);

        Vector3 arrival = SentArrival();
        Vector3 expected = destination.Position + front * (150 + PortalRules.ArrivalClearance);
        Assert.Multiple(() => {
            Assert.That(InDestination(destination.Value, arrival), Is.False);
            Assert.That(Vector3.Distance(arrival, expected), Is.LessThan(0.01f), $"{arrival} vs {expected}");
        });
    }

    // FrontOffset 0 moves one block (150) along the axis: on the edge of a 300 box, which the client's test includes.
    [Test]
    public void SameMap_ArrivalOnTheEdge_StandsPastIt() {
        FieldPortal destination = StartSameMap(PortalActionType.Touch, 0, 0, Box);

        Assert.That(Field.UsePortal(test.Session, 1, ""), Is.True);

        Vector3 arrival = SentArrival();
        Assert.Multiple(() => {
            Assert.That(InDestination(destination.Value, arrival), Is.False);
            Assert.That(Vector3.Distance(arrival, destination.Position), Is.EqualTo(150 + PortalRules.ArrivalClearance).Within(0.01f));
        });
    }

    // A FrontOffset past the box (425 in a 300 box) keeps its spot.
    [Test]
    public void SameMap_ArrivalPastTheBox_IsKept() {
        FieldPortal destination = StartSameMap(PortalActionType.Touch, 270, 425, Box);

        Assert.That(Field.UsePortal(test.Session, 1, ""), Is.True);

        Vector3 expected = destination.Position + destination.Transform.FrontAxis * 425;
        Assert.That(Vector3.Distance(SentArrival(), expected), Is.LessThan(0.01f));
    }

    // The client's box is moved by the xblock offset: 25 along the axis is 75 from the centre of a box moved 100 along it.
    [Test]
    public void SameMap_ArrivalInTheOffsetBox_StandsPastIt() {
        FieldPortal destination = StartSameMap(PortalActionType.Touch, 0, 25, Box, new Vector3(0, -100, 0));

        Assert.That(Field.UsePortal(test.Session, 1, ""), Is.True);

        Vector3 arrival = SentArrival();
        Vector3 expected = destination.Position + new Vector3(0, -100, 0) + destination.Transform.FrontAxis * (150 + PortalRules.ArrivalClearance);
        Assert.Multiple(() => {
            Assert.That(InDestination(destination.Value, arrival), Is.False);
            Assert.That(Vector3.Distance(arrival, expected), Is.LessThan(0.01f), $"{arrival} vs {expected}");
        });
    }

    // A box far below the position (a pit's catch zone that sends back up): the spot at the position is not in it and is
    // kept, though the server's allowance box at the position alone holds it.
    [Test]
    public void SameMap_ArrivalAboveAFarBox_IsKept() {
        FieldPortal destination = StartSameMap(PortalActionType.Touch, 0, 0, Box, new Vector3(0, 0, -1200));

        Assert.That(Field.UsePortal(test.Session, 1, ""), Is.True);

        Vector3 expected = destination.Position + destination.Transform.FrontAxis * 150;
        Assert.That(Vector3.Distance(SentArrival(), expected), Is.LessThan(0.01f));
    }

    // A destination entered by key is not entered on contact: its spot is kept.
    [Test]
    public void SameMap_InteractDestination_IsKept() {
        FieldPortal destination = StartSameMap(PortalActionType.Interact, 0, 0, Box);

        Assert.That(Field.UsePortal(test.Session, 1, ""), Is.True);

        Vector3 expected = destination.Position;
        Assert.That(Vector3.Distance(SentArrival(), expected), Is.LessThan(0.01f));
    }

    // Cross map: the field's portal with FrontOffset 0 placed the player at the box centre.
    [TestCase(PortalActionType.Touch, 0f, 165f)]
    [TestCase(PortalActionType.Touch, 425f, 425f)]
    [TestCase(PortalActionType.Interact, 0f, 0f)]
    public void CrossMap_Arrival(PortalActionType action, float frontOffset, float along) {
        Start();
        // What the entry reads besides the portal: the field's collections and instance, its entry lock, the animation.
        FieldEntryTests.Complete(Field);
        typeof(FieldManager).GetField("entryLock", Any)!.SetValue(Field, new object());
        test.Session.Animation = new AnimationManager((IActor) test.Session.Player);
        var portal = new Portal(2, 2000901, 1, PortalType.Field, action, new Vector3(600, 900, 300), new Vector3(0, 0, 270), Box,
            frontOffset, 0, false, false, true);
        var entities = (MapEntityMetadata) RuntimeHelpers.GetUninitializedObject(typeof(MapEntityMetadata));
        typeof(MapEntityMetadata).GetField("<Portals>k__BackingField", Any)!.SetValue(entities, new Dictionary<int, Portal> { [2] = portal });
        typeof(FieldManager).GetField("<Entities>k__BackingField", Any)!.SetValue(Field, entities);

        GameSession session = test.Session;
        FieldPlayer player = Field.SpawnPlayer(session, session.Player.Value, 2);

        Vector3 expected = portal.Position.Offset(along, portal.Rotation);
        Assert.Multiple(() => {
            Assert.That(Vector3.Distance(player.Position, expected), Is.LessThan(0.01f), $"{player.Position} vs {expected}");
            if (action is PortalActionType.Touch) {
                Assert.That(InDestination(portal, player.Position), Is.False);
            }
        });
    }
}
