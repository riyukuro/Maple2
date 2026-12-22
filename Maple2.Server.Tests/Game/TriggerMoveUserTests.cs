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

    // The one other map the test data has; every other id is a map with no metadata.
    private const int OtherMap = 90000771, MissingMap = 900007711;

    private sealed class Sink : Serilog.Core.ILogEventSink {
        public readonly System.Collections.Generic.List<Serilog.Events.LogEvent> Events = [];
        public void Emit(Serilog.Events.LogEvent logEvent) => Events.Add(logEvent);
    }

    // The script's log, with the script in its state "end".
    private Sink LogOfTheScript() {
        var sink = new Sink();
        object owner = typeof(Maple2.Server.Game.Trigger.TriggerContext).GetField("owner", Any)!.GetValue(context)!;
        var script = (Maple2.Server.Game.Trigger.Helpers.Trigger) typeof(FieldTrigger).GetField("trigger", Any)!.GetValue(owner)!;
        typeof(FieldTrigger).GetField("state", Any)!.SetValue(owner, new Maple2.Server.Game.Trigger.Helpers.TriggerState(script, script.States[0], context));
        typeof(Maple2.Server.Game.Trigger.TriggerContext).GetField("logger", Any)!.SetValue(context,
            new Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger());
        return sink;
    }

    // A script that names a map no data has (52000181 names 520001781 a second after the arrival, KR and NA alike): the
    // move is skipped, as on the original server, which sends no packet for it. The player stays,
    // sees no error box, and the server's log names the map and the script.
    [TestCase("""<action name="move_user" map_id="900007711" portal_id="1" />""")]
    [TestCase("""<action name="move_user" map_id="900007711" portal_id="1" box_id="1" />""")]
    [TestCase("""<action name="move_random_user" map_id="900007711" portal_id="1" box_id="1" count="1" />""")]
    public void AMoveToAMapWithNoData_IsSkippedWithoutAnErrorBox(string action) {
        StartField();
        test.AddEnterableMap(TestGameSession.Map(OtherMap));
        FieldManager field = Field;
        Sink log = LogOfTheScript();

        Action(action);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.Empty, "no packet, so no error box");
            Assert.That(Field, Is.SameAs(field));
            Assert.That(test.Session.Player.Position, Is.EqualTo(Vector3.Zero));
            Assert.That(log.Events.Where(line => line.Level == Serilog.Events.LogEventLevel.Warning).Select(line => line.RenderMessage()),
                Is.EqualTo(new[] { $"Trigger \"main\" of map {Field.MapId}, state \"end\": \"{action.Split('"')[1]}\" to map {MissingMap} skipped, the map has no metadata" }));
        });
    }

    // Nobody in the box: nothing to skip, so no line.
    [Test]
    public void AMoveToAMapWithNoData_WithNobodyInTheBox_LogsNothing() {
        StartField();
        Sink log = LogOfTheScript();

        Action($"""<action name="move_user" map_id="{MissingMap}" portal_id="1" box_id="2" />""");

        Assert.That(log.Events.Where(line => line.Level >= Serilog.Events.LogEventLevel.Warning), Is.Empty);
    }

    // A map the data has is still asked for: one that takes GM accounts only answers with its notice and the error, and
    // the script logs nothing.
    [Test]
    public void AMoveToAGmMap_IsStillAnswered() {
        StartField();
        test.AddEnterableMap(TestGameSession.Map(OtherMap) with { Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true, EnterAdminLevel: 1) });

        Sink log = LogOfTheScript();

        Action($"""<action name="move_user" map_id="{OtherMap}" portal_id="1" box_id="1" />""");

        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] {
            Convert.ToHexString(Maple2.Server.Core.Packets.NoticePacket.MessageBox(StringCode.s_field_limit_admin).ToArray()),
            Convert.ToHexString(Maple2.Server.Game.Packets.FieldEnterPacket.Error(Maple2.Model.Error.MigrationError.s_move_err_default).ToArray()),
        }));
        Assert.That(log.Events.Where(line => line.Level >= Serilog.Events.LogEventLevel.Warning), Is.Empty);
    }
}
