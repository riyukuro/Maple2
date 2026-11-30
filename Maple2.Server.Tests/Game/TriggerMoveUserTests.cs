using System;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Tests.Game;

// The trigger actions that move the players inside the field: the server keeps the position it sent, so a box check
// right after the move (a user_detected, a mini game start) finds the player in the target box before any client
// sync arrives. Made-up ids; the field has a flat test navmesh, as the moves check the target against it.
public class TriggerMoveUserTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    // Box 1 holds the player at the origin, box 2 is the target on the navmesh.
    private static readonly Ms2TriggerBox Start1 = new(Vector3.Zero, new Vector3(300, 300, 300), 1, true);
    private static readonly Ms2TriggerBox Target = new(new Vector3(1000, 0, 0), new Vector3(300, 300, 300), 2, true);

    private void StartField() {
        Start(Start1, Target);
        test.Session.Player.Position = Vector3.Zero;
        FieldInfo portals = typeof(FieldManager).GetField("fieldPortals", Any)!;
        portals.SetValue(Field, Activator.CreateInstance(portals.FieldType));
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(Field, TriggerHallGameTests.FlatNavigation());
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, Field);
        // The target portal lies in box 2, the start portal in box 1.
        Field.SpawnPortal(new Portal(21, 0, 0, PortalType.Field, PortalActionType.Touch, new Vector3(1000, 0, 0), Vector3.Zero,
            new Vector3(100, 100, 100), 0, 0, false, false, false));
        test.TakeSent();
    }

    private bool InTarget() => Condition("""<condition name="user_detected" box_ids="2" />""");

    // move_user (the same map): the player is in the target box at once, with no position from the client.
    [Test]
    public void MoveUser_TheServerPositionIsTheTargetBox() {
        StartField();
        Assert.That(InTarget(), Is.False);

        Action($"""<action name="move_user" map_id="{Field.MapId}" portal_id="21" box_id="1" />""");

        Assert.That(InTarget(), Is.True);
        Assert.That(Condition("""<condition name="user_detected" box_ids="1" />"""), Is.False);
    }

    // move_to_portal: the same, for the players of the box with the tag (0 takes every tag).
    [Test]
    public void MoveToPortal_TheServerPositionIsTheTargetBox() {
        StartField();

        Action("""<action name="move_to_portal" user_tag_id="0" portal_id="21" box_id="1" />""");

        Assert.That(InTarget(), Is.True);
    }

    // move_user_to_box: the players outside the box go to the portal.
    [Test]
    public void MoveUserToBox_TheServerPositionIsTheTargetBox() {
        StartField();

        Action("""<action name="move_user_to_box" box_id="1" portal_id="21" />""");
        Assert.That(InTarget(), Is.False, "the player stands in box 1: nobody moves");

        Action("""<action name="move_user_to_box" box_id="2" portal_id="21" />""");
        Assert.That(InTarget(), Is.True);
    }

    // move_user_to_pos: every player goes to the position.
    [Test]
    public void MoveUserToPos_TheServerPositionIsThePosition() {
        StartField();

        Action("""<action name="move_user_to_pos" pos="1000,0,0" rot="0,0,90" />""");

        Assert.That(InTarget(), Is.True);
        Assert.That(test.Session.Player.Rotation.Z, Is.EqualTo(90f).Within(0.01f));
    }

    // move_random_user (the field's own map, count 1): the one chosen player of the box is moved.
    [Test]
    public void MoveRandomUser_TheServerPositionIsTheTargetBox() {
        StartField();

        Action($"""<action name="move_random_user" map_id="{Field.MapId}" portal_id="21" box_id="1" count="1" />""");

        Assert.That(InTarget(), Is.True);
    }

    // A move the navmesh refuses leaves the player where it was, as nothing was sent.
    [Test]
    public void MoveUserToPos_OffTheNavMeshKeepsThePosition() {
        StartField();

        Action("""<action name="move_user_to_pos" pos="9000,0,0" rot="0,0,90" />""");

        Assert.That(test.Session.Player.Position, Is.EqualTo(Vector3.Zero));
        Assert.That(Condition("""<condition name="user_detected" box_ids="1" />"""), Is.True);
    }

    // The mini game starts right after the move: the record is made for the player in the target box.
    [Test]
    public void StartMiniGame_SeesThePlayerMovedIntoTheBox() {
        StartField();

        Action($"""<action name="move_user" map_id="{Field.MapId}" portal_id="21" box_id="1" />""");
        Action("""<action name="start_mini_game" box_id="2" round="3" game_name="test" is_show_result_ui="1" />""");

        Assert.That(test.Session.MiniGameRecord, Is.Not.Null);
        Assert.That(test.Session.MiniGameRecord!.TotalRounds, Is.EqualTo(3));
    }
}
