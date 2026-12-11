using System;
using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection;
using System.Xml;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Trigger.Helpers;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// A field's triggers when the field is made (FieldManager.StartTriggers): only their first onEnter runs. The first
// condition test comes with the first field update, which runs only once a player is in the field. 52000091_Trigger
// routes a player of quest 50100570 by quest_user_detected in box 9001; tested with nobody in the field, its negate
// branch held and Orde's scene never came.
public class TriggerFieldStartTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int QuestId = 50100570;
    private const int WatcherId = 8;

    // As 52000091_Trigger's first state: nobody of the quest in the box -> "b", a player who can complete it -> "a".
    private const string Router = "<ms2><state name=\"check\">"
        + "<condition name=\"quest_user_detected\" negate=\"true\" box_ids=\"9000\" quest_ids=\"50100570\" quest_states=\"2\"><transition state=\"b\" /></condition>"
        + "<condition name=\"quest_user_detected\" box_ids=\"9000\" quest_ids=\"50100570\" quest_states=\"2\"><transition state=\"a\" /></condition>"
        + "</state><state name=\"a\" /><state name=\"b\" /></ms2>";

    // watcher: its first state goes to "early" while "up" is still 0 and to "late" once it is 1. spawner: sets the
    // watcher's "up" in its first onEnter (as 02000300's main spawns 1099 that mobspawn waits on).
    private const string Watcher = "<ms2><state name=\"wait\">"
        + "<condition name=\"user_value\" key=\"up\" value=\"0\"><transition state=\"early\" /></condition>"
        + "<condition name=\"user_value\" key=\"up\" value=\"1\"><transition state=\"late\" /></condition>"
        + "</state><state name=\"early\" /><state name=\"late\" /></ms2>";
    private const string Spawner = "<ms2><state name=\"start\"><onEnter>"
        + "<action name=\"set_user_value\" trigger_id=\"8\" key=\"up\" value=\"1\" />"
        + "</onEnter></state></ms2>";

    // A first state that does not ask for a player.
    private const string Always = "<ms2><state name=\"start\">"
        + "<condition name=\"always\"><transition state=\"next\" /></condition>"
        + "</state><state name=\"next\" /></ms2>";

    private TriggerCache cache = null!;

    [TearDown]
    public void DisposeCache() => cache?.Dispose();

    // The field with box 9000 and no player in it, as a field is when it is made.
    private void EmptyField() {
        Start(new Ms2TriggerBox(Vector3.Zero, new Vector3(300, 300, 300), 9000, true));
        test.Session.Player.Position = Vector3.Zero;
        cache = new TriggerCache(null!);
        typeof(FieldManager).GetField("<TriggerCache>k__BackingField", Any)!.SetValue(Field, cache);
        typeof(FieldManager).GetField("fieldTriggers", Any)!.SetValue(Field, new ConcurrentDictionary<string, FieldTrigger>());
        typeof(FieldManager).GetField(nameof(FieldManager.UserValues), Any)!.SetValue(Field, new TriggerUserValues());
        typeof(MapMetadata).GetField("<XBlock>k__BackingField", Any)!.SetValue(Field.Metadata, "xblock");
        Field.Players.Clear();
    }

    private FieldTrigger Add(int id, string name, string xml) {
        var document = new XmlDocument();
        document.LoadXml(xml);
        cache.AddReplace(("xblock", name), TriggerCache.ParseTrigger("xblock", name, document));
        FieldTrigger? trigger = Field.AddTrigger(new TriggerModel(id, name, Vector3.Zero, Vector3.Zero));
        Assert.That(trigger, Is.Not.Null);
        return trigger!;
    }

    private void PlayerEnters() => Field.Players[test.Session.Player.ObjectId] = test.Session.Player;

    private long tick;

    // The triggers' part of FieldManager.Update, which runs once a player is in the field: the first tests the first
    // state's conditions, the next enters the state they chose.
    private void Updates(int count) {
        tick = Math.Max(tick, Field.FieldTick);
        for (int i = 0; i < count; i++) {
            FieldTrigger.UpdateAll(Field.EnumerateTrigger(), tick += 1_000_000);
        }
    }

    private static string? State(FieldTrigger trigger) => StateField(trigger, "state");

    // The state a passed condition chose, entered at the trigger's next update.
    private static string? Chosen(FieldTrigger trigger) => StateField(trigger, "nextState");

    private static string? StateField(FieldTrigger trigger, string field) =>
        ((TriggerState?) typeof(FieldTrigger).GetField(field, Any)!.GetValue(trigger))?.Name;

    // Started: the first onEnter ran, no condition was tested.
    private static void Started(FieldTrigger trigger, string first) {
        Assert.That(State(trigger), Is.EqualTo(first));
        Assert.That(Chosen(trigger), Is.Null, "no condition is tested while the field is empty");
    }

    [Test]
    public void FirstStateAsksForAQuestPlayer_TheArrivingPlayerGetsTheirBranch() {
        EmptyField();
        FieldTrigger router = Add(1, "router", Router);

        Field.StartTriggers();
        Started(router, "check");

        test.SetQuest(QuestId, QuestState.Started);
        PlayerEnters();
        Updates(2);

        Assert.That(State(router), Is.EqualTo("a"));
    }

    [Test]
    public void EveryFirstOnEnterRunsBeforeAnyCondition() {
        EmptyField();
        FieldTrigger watcher = Add(WatcherId, "watcher", Watcher);
        FieldTrigger spawner = Add(9, "spawner", Spawner);

        Field.StartTriggers();
        Started(watcher, "wait");

        // The watcher is ticked first: it still sees the spawner's first onEnter, run at the field's start.
        PlayerEnters();
        FieldTrigger.UpdateAll(new[] { watcher, spawner }, tick = Field.FieldTick + 1_000_000);
        FieldTrigger.UpdateAll(new[] { watcher, spawner }, tick += 1_000_000);

        Assert.That(State(watcher), Is.EqualTo("late"));
    }

    [Test]
    public void FirstStateWithoutAPlayerCondition_MovesOnAtTheFirstUpdate() {
        EmptyField();
        FieldTrigger trigger = Add(1, "always", Always);

        Field.StartTriggers();
        Started(trigger, "start");

        PlayerEnters();
        Updates(2);

        Assert.That(State(trigger), Is.EqualTo("next"));
    }
}
