using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.Manager;

// The lobby's dungeon enter portal (RoomDungeon 9, DungeonManager.EnterInitField) moves the player to the room's first
// field. The client sends it only from that portal: alive, in the lobby, in reach of an enabled portal of that type.
// The room, its fields and the portal are made up.
public class DungeonEnterFirstFieldTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Room = 23050601;
    private const int LobbyMap = 23050602;
    private const int Stage1 = 23050603;
    private static readonly Vector3 Stand = new(300, 600, 1500);

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private DungeonFieldManager lobby = null!;
    private DungeonFieldManager stage1 = null!;
    private FieldPortal portal = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, LobbyMap) with { FieldIds = [Stage1] };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
        test.Start();
        test.EnterDungeon(room);
        lobby = (DungeonFieldManager) session.Field!;
        FieldInfo portals = typeof(FieldManager).GetField("fieldPortals", Any)!;
        portals.SetValue(lobby, Activator.CreateInstance(portals.FieldType));
        stage1 = test.AddRoomField(Stage1);
        session.Player.Position = Stand;
        portal = lobby.SpawnPortal(new Portal(1, 0, 0, PortalType.DungeonEnter, PortalActionType.Interact, Stand, Vector3.Zero,
            new Vector3(150, 150, 150), 0, 0, true, true, true));
        test.TakeSent();
    }

    private bool Entered() {
        try {
            session.Dungeon.EnterInitField();
        } catch (Exception) {
            // The test has no field factory for the move itself; the room's clock starting is the enter.
        }
        return stage1.DungeonRoomRecord.StartTick != 0;
    }

    [Test]
    public void AtTheEnterPortal_EntersTheFirstField() {
        Assert.That(Entered(), Is.True);
    }

    [Test]
    public void AwayFromThePortal_IsIgnored() {
        session.Player.Position = Stand + new Vector3(2000, 0, 0);
        Assert.That(Entered(), Is.False);
    }

    [Test]
    public void ADisabledPortal_IsIgnored() {
        portal.Enabled = false;
        Assert.That(Entered(), Is.False);
    }

    [Test]
    public void APortalOfAnotherType_IsIgnored() {
        portal.Enabled = false;
        lobby.SpawnPortal(portal.Value with { Id = 2, Type = PortalType.Field });
        Assert.That(Entered(), Is.False);
    }

    [Test]
    public void WhileDead_IsIgnored() {
        typeof(FieldPlayer).GetField("isDead", Any)!.SetValue(session.Player, true);
        Assert.That(Entered(), Is.False);
    }

    [Test]
    public void FromALaterField_IsIgnored() {
        session.Field = stage1;
        Assert.That(Entered(), Is.False);
    }

    // Leaving the party's dungeon forgets the lobby too, so no later request reaches a room the player left.
    [Test]
    public void ADungeonCleared_ForgetsTheLobby() {
        session.Field = null;
        session.Dungeon.SetDungeon(0, 0, false);
        Assert.That(session.Dungeon.Lobby, Is.Null);
    }
}
