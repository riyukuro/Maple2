using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Security;
using System.Xml;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Trigger;
using Maple2.Server.Game.Trigger.Helpers;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// A script that moves to a state it does not have stops there; when it left a cinematic open or the players
// locked (KR 52000092 after quest 50100520: set_cinematic_ui 1, then a move to a completion state for quest 50100520 that the script never defines),
// the trigger closes the cinematic and unlocks the players once.
public class TriggerStuckCinematicTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private TestGameSession test = null!;
    private FieldManager field = null!;
    private FieldTrigger trigger = null!;
    private long tick;

    private void Setup(string enter) {
        SetupStates("<state name=\"scene\"><onEnter>" + enter + "</onEnter>"
            + "<condition name=\"true\"><transition state=\"gone\" /></condition></state>");
    }

    private void SetupStates(string states) {
        test = new TestGameSession();
        test.Start();
        field = test.Session.Field!;
        typeof(FieldManager).GetField("fieldProperties", Any)!.SetValue(field, new ConcurrentDictionary<FieldProperty, IFieldProperty>());
        var document = new XmlDocument();
        document.LoadXml("<ms2>" + states + "</ms2>");
        var cache = new TriggerCache(null!);
        cache.AddReplace(("xblock", "main"), TriggerCache.ParseTrigger("xblock", "main", document));
        typeof(FieldManager).GetField("<TriggerCache>k__BackingField", Any)!.SetValue(field, cache);
        typeof(FieldManager).GetField("fieldTriggers", Any)!.SetValue(field, new ConcurrentDictionary<string, FieldTrigger>());
        typeof(FieldManager).GetField(nameof(FieldManager.UserValues), Any)!.SetValue(field, new TriggerUserValues());
        typeof(MapMetadata).GetField("<XBlock>k__BackingField", Any)!.SetValue(field.Metadata, "xblock");
        trigger = field.AddTrigger(new TriggerModel(1, "main", Vector3.Zero, Vector3.Zero))!;
        tick = Environment.TickCount64;
        test.TakeSent();
        Step(); // enters the first state; Setup's condition moves on to the missing state in the same update
    }

    private void Step(int count = 1, long by = 100_000) {
        for (int i = 0; i < count; i++) {
            tick += by;
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(field, tick);
            trigger.Update(tick);
        }
    }

    // Each Cinematic packet as (command, first byte or -1), and each FieldProperty one as (command, type).
    private (List<(byte, int)> Cinematic, List<(byte, byte)> Property) Sent() {
        var cinematic = new List<(byte, int)>();
        var property = new List<(byte, byte)>();
        foreach (byte[] packet in test.TakeSent()) {
            var reader = new ByteReader(packet, 2);
            switch (TestGameSession.Op(packet)) {
                case SendOp.Cinematic:
                    byte command = reader.ReadByte();
                    cinematic.Add((command, reader.Available > 0 ? reader.ReadByte() : -1));
                    break;
                case SendOp.FieldProperty:
                    property.Add((reader.ReadByte(), reader.ReadByte()));
                    break;
            }
        }
        return (cinematic, property);
    }

    [Test]
    public void OpenCinematicAndLock_AreGivenBackOnce() {
        Setup("<action name=\"set_cinematic_ui\" type=\"1\" /><action name=\"set_cinematic_ui\" type=\"3\" /><action name=\"lock_my_pc\" is_lock=\"1\" />");
        (List<(byte, int)> cinematic, List<(byte, byte)> property) = Sent();
        // the script's key mode on (1, true) and view (3); then key mode off (1, false) and close (2)
        Assert.That(cinematic.Select(x => x.Item1), Is.EqualTo(new byte[] { 1, 3, 1, 2 }));
        Assert.That(cinematic[0].Item2, Is.EqualTo(1));
        Assert.That(cinematic[2].Item2, Is.EqualTo(0));
        // LockPlayer (4) added (1), then removed (2)
        Assert.That(property, Is.EqualTo(new List<(byte, byte)> { (1, 4), (2, 4) }));
        Assert.That(field.GetFieldProperty(FieldProperty.LockPlayer), Is.Not.InstanceOf<FieldPropertyLockPlayer>());

        Step(3);
        Assert.That(Sent().Cinematic, Is.Empty);
    }

    // Only what is still open is given back: a key mode only gets its key mode turned off.
    [Test]
    public void KeyModeOnly_TurnsItOff() {
        Setup("<action name=\"set_cinematic_ui\" type=\"1\" />");
        (List<(byte, int)> cinematic, List<(byte, byte)> property) = Sent();
        Assert.That(cinematic, Is.EqualTo(new List<(byte, int)> { (1, 1), (1, 0) }));
        Assert.That(property, Is.Empty);
    }

    // A script that closed its cutscene itself gets nothing more.
    [Test]
    public void ClosedCinematic_SendsNothing() {
        Setup("<action name=\"set_cinematic_ui\" type=\"1\" /><action name=\"set_cinematic_ui\" type=\"3\" /><action name=\"lock_my_pc\" is_lock=\"1\" />"
            + "<action name=\"set_cinematic_ui\" type=\"0\" /><action name=\"set_cinematic_ui\" type=\"2\" /><action name=\"lock_my_pc\" is_lock=\"0\" />");
        (List<(byte, int)> cinematic, List<(byte, byte)> property) = Sent();
        // only the script's own four and two
        Assert.That(cinematic.Select(x => x.Item1), Is.EqualTo(new byte[] { 1, 3, 1, 2 }));
        Assert.That(property, Is.EqualTo(new List<(byte, byte)> { (1, 4), (2, 4) }));
    }

    private const string OpenAndLock = "<action name=\"set_cinematic_ui\" type=\"1\" /><action name=\"set_cinematic_ui\" type=\"3\" />"
        + "<action name=\"lock_my_pc\" is_lock=\"1\" />";

    // A state with no condition and no transition can never be left (KR 52000150's contents_trigger end state
    // keeps the key mode on): 10 s after it was entered the trigger gives the players back, once.
    [Test]
    public void DeadEndState_GivesBackAfterTenSeconds() {
        SetupStates("<state name=\"scene\"><onEnter>" + OpenAndLock + "</onEnter></state>");
        (List<(byte, int)> cinematic, List<(byte, byte)> property) = Sent();
        Assert.That(cinematic.Select(x => x.Item1), Is.EqualTo(new byte[] { 1, 3 }));
        Assert.That(property, Is.EqualTo(new List<(byte, byte)> { (1, 4) }));

        Step(9, 1_000);
        Assert.That(Sent().Cinematic, Is.Empty);

        Step(1, 1_000);
        (cinematic, property) = Sent();
        Assert.That(cinematic, Is.EqualTo(new List<(byte, int)> { (1, 0), (2, -1) }));
        Assert.That(property, Is.EqualTo(new List<(byte, byte)> { (2, 4) }));

        Step(20, 1_000);
        (cinematic, property) = Sent();
        Assert.That(cinematic, Is.Empty);
        Assert.That(property, Is.Empty);
    }

    // A long cutscene whose state still has a condition is never cut, however long it waits.
    [Test]
    public void StateWithCondition_IsNotCut() {
        SetupStates("<state name=\"scene\"><onEnter>" + OpenAndLock + "</onEnter>"
            + "<condition name=\"wait_tick\" wait_tick=\"30000\"><transition state=\"end\" /></condition></state>"
            + "<state name=\"end\"><onEnter><action name=\"set_cinematic_ui\" type=\"0\" /><action name=\"set_cinematic_ui\" type=\"2\" /></onEnter></state>");
        Sent();

        Step(60, 1_000);
        (List<(byte, int)> cinematic, List<(byte, byte)> property) = Sent();
        Assert.That(cinematic, Is.Empty);
        Assert.That(property, Is.Empty);
    }

    // A state whose only condition names no state can never be left either (KR 52000092 after quest 50100520, and
    // 52020006 and 52020033 after the skip key: set_cinematic_ui 1, then a wait_tick with no transition): it is given
    // back as a dead end, once, however often the condition passes.
    [Test]
    public void ConditionWithoutTransition_IsADeadEnd() {
        SetupStates("<state name=\"scene\"><onEnter><action name=\"set_cinematic_ui\" type=\"1\" /></onEnter>"
            + "<condition name=\"wait_tick\" wait_tick=\"5000\" /></state>");
        Assert.That(Sent().Cinematic, Is.EqualTo(new List<(byte, int)> { (1, 1) }));

        Step(9, 1_000);
        Assert.That(Sent().Cinematic, Is.Empty);

        Step(1, 1_000);
        Assert.That(Sent().Cinematic, Is.EqualTo(new List<(byte, int)> { (1, 0) }));
        Assert.That(field.CinematicHold.KeyMode, Is.Empty);

        Step(20, 1_000);
        Assert.That(Sent().Cinematic, Is.Empty);
    }

    // Every shipped state that names no transition anywhere, entered with the key mode on: the trigger gives the key
    // mode back unless the state waits for the skip key or moves the players to another map (the client ends the key
    // mode itself when it unloads the old world: WorldService @0x141bcf8d0 resets the scene, UISceneGame @0x141ac78f0).
    // Needs MS2_DATA_FOLDER (and optionally MS2_PLAYED_CLIENT_XML) as TriggerDataParseTests; ignored without a pack.
    [Test]
    public void ShippedStatesWithoutTransition_GiveTheKeyModeBack() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        List<TriggerMetadata> scripts;
        using (var dataReader = new M2dReader(Path.Combine(root, "Xml.m2d"))) {
            M2dReader? playedReader = !string.IsNullOrEmpty(playedPath) && System.IO.File.Exists(playedPath) ? new M2dReader(playedPath) : null;
            try {
                var mapper = new TriggerMapper(dataReader, playedReader);
                mapper.Process();
                scripts = mapper.Results.ToList();
            } finally {
                playedReader?.Dispose();
            }
        }

        int tried = 0;
        var stuck = new List<string>();
        foreach (TriggerMetadata script in scripts) {
            var source = new XmlDocument();
            source.LoadXml(script.Xml);
            _ = int.TryParse(new string(script.MapXBlock.TakeWhile(char.IsDigit).ToArray()), out int mapId);
            foreach (XmlElement state in source.DocumentElement!.SelectNodes("state")!.OfType<XmlElement>()) {
                if (state.SelectSingleNode(".//transition") != null || MovesToAnotherMap(state, mapId)) {
                    continue;
                }
                string name = state.GetAttribute("name");
                SetupStates("<state name=\"keymode_probe\"><onEnter><action name=\"set_cinematic_ui\" type=\"1\" />"
                    + "<transition state=\"" + SecurityElement.Escape(name) + "\" /></onEnter></state>" + source.DocumentElement.InnerXml);
                Step(1, 1_000); // enters the state
                Step((int) (TriggerContext.DeadEndReleaseTick / 1_000) + 1, 1_000);
                if (trigger.Context.TryGetSkip(out _)) {
                    continue; // waits for the skip key, which moves it on
                }
                tried++;
                if (field.CinematicHold.KeyMode.Contains(trigger.Context)) {
                    stuck.Add($"{script.MapXBlock}/{script.Name} {name}");
                }
            }
        }
        Assert.That(tried, Is.GreaterThan(0));
        Assert.That(stuck, Is.Empty, $"{stuck.Count} of {tried} states keep the key mode on:\n" + string.Join("\n", stuck.Take(40)));
    }

    private static bool MovesToAnotherMap(XmlElement state, int mapId) {
        foreach (XmlElement action in state.SelectNodes(".//action")!.OfType<XmlElement>()) {
            string name = action.GetAttribute("name").Replace("_", string.Empty);
            if (name is "moveuser" or "moverandomuser" && int.TryParse(action.GetAttribute("map_id"), out int target)
                && target != 0 && target != mapId) {
                return true;
            }
        }
        return false;
    }

    // A change another trigger of the field makes after the dead end was entered (here a new cutscene) is left
    // to that trigger.
    [Test]
    public void DeadEndState_LeavesALaterCutsceneAlone() {
        SetupStates("<state name=\"scene\"><onEnter>" + OpenAndLock + "</onEnter></state>");
        Sent();

        Step(5, 1_000);
        trigger.Context.SetCinematicUi(3, string.Empty, false);
        Sent();

        Step(20, 1_000);
        Assert.That(Sent().Cinematic, Is.Empty);
    }

    // The lock and the cinematic are field-wide: when another trigger set them too, the stuck trigger leaves them
    // on for it.
    [Test]
    public void DeadEndState_LeavesAnotherTriggersLockOn() {
        SetupStates("<state name=\"scene\"><onEnter>" + OpenAndLock + "</onEnter></state>");
        Sent();
        FieldTrigger other = field.AddTrigger(new TriggerModel(2, "main", Vector3.Zero, Vector3.Zero))!;
        other.Context.LockMyPc(true);
        // set at the same tick as the dead end was entered, so it is not a later change
        field.CinematicHold.ChangeTick = trigger.Context.StartTick;
        Sent();

        Step(10, 1_000);
        (List<(byte, int)> cinematic, List<(byte, byte)> property) = Sent();
        Assert.That(cinematic, Is.EqualTo(new List<(byte, int)> { (1, 0), (2, -1) }));
        Assert.That(property, Is.Empty);
        Assert.That(field.GetFieldProperty(FieldProperty.LockPlayer), Is.InstanceOf<FieldPropertyLockPlayer>());
    }

    // A state with no condition that sets a skip state waits for the player's skip key (KR 51000001's intro):
    // the skip moves it on, so nothing is given back.
    [Test]
    public void DeadEndState_WaitingForSkip_IsNotCut() {
        SetupStates("<state name=\"intro\"><onEnter>" + OpenAndLock + "<action name=\"set_skip\" state=\"tutorial\" /></onEnter></state>"
            + "<state name=\"tutorial\"><onEnter><action name=\"set_cinematic_ui\" type=\"0\" /><action name=\"set_cinematic_ui\" type=\"2\" /></onEnter></state>");
        Sent();

        Step(30, 1_000);
        (List<(byte, int)> cinematic, List<(byte, byte)> property) = Sent();
        Assert.That(cinematic, Is.Empty);
        Assert.That(property, Is.Empty);
    }

    // The guild raid rooms (KR 02100002_bf 01_maincontrol and four more) show their captions with
    // set_cinematic_intro, which turns the client's key mode on, and end them with close_cinematic alone: the close
    // turns the key mode off before it hides the pane, else the players stay locked for the rest of the room.
    [Test]
    public void IntroThenCloseCinematic_TurnsTheKeyModeOff() {
        SetupStates("<state name=\"caption\"><onEnter><action name=\"set_cinematic_intro\" text=\"$02100002_BF__01_MAINCONTROL__0$\" />"
            + "<action name=\"set_skip\" state=\"close\" /></onEnter>"
            + "<condition name=\"true\"><transition state=\"close\" /></condition></state>"
            + "<state name=\"close\"><onEnter><action name=\"set_skip\" /><action name=\"close_cinematic\" /></onEnter>"
            + "<condition name=\"wait_tick\" wait_tick=\"3000000\"><transition state=\"close\" /></condition></state>");
        Step();
        List<(byte, int)> cinematic = Sent().Cinematic;
        // Intro (12), skip set (4), skip cleared (4), key mode off (1, false), close (2)
        Assert.That(cinematic.Select(x => x.Item1), Is.EqualTo(new byte[] { 12, 4, 4, 1, 2 }));
        Assert.That(cinematic[3].Item2, Is.EqualTo(0));
        Assert.That(field.CinematicHold.KeyMode, Is.Empty);

        Step(30, 1_000);
        Assert.That(Sent().Cinematic, Is.Empty);
    }

    // The intro and the opening text turn the key mode on in the client as set_cinematic_ui 1 does, so a script
    // stuck after one gets its key mode turned off too.
    [TestCase("<action name=\"set_cinematic_intro\" text=\"caption\" />", (byte) 12)]
    [TestCase("<action name=\"set_cinematic_ui\" type=\"9\" script=\"caption\" />", (byte) 11)]
    public void IntroOrOpeningLeftOn_KeyModeIsGivenBack(string action, byte command) {
        Setup(action);
        Assert.That(Sent().Cinematic.Select(x => (x.Item1, x.Item1 == 1 ? x.Item2 : -1)),
            Is.EqualTo(new List<(byte, int)> { (command, -1), (1, 0) }));
    }

    // Giving back a cinematic whose key mode another trigger still holds only closes the pane.
    [Test]
    public void DeadEndState_LeavesAnotherTriggersKeyModeOn() {
        SetupStates("<state name=\"scene\"><onEnter>" + OpenAndLock + "</onEnter></state>");
        Sent();
        FieldTrigger other = field.AddTrigger(new TriggerModel(2, "main", Vector3.Zero, Vector3.Zero))!;
        other.Context.SetCinematicUi(1, string.Empty, false);
        field.CinematicHold.ChangeTick = trigger.Context.StartTick;
        Sent();

        Step(10, 1_000);
        (List<(byte, int)> cinematic, List<(byte, byte)> property) = Sent();
        Assert.That(cinematic, Is.EqualTo(new List<(byte, int)> { (2, -1) }));
        Assert.That(property, Is.EqualTo(new List<(byte, byte)> { (2, 4) }));
        Assert.That(field.CinematicHold.KeyMode, Is.EquivalentTo(new[] { other.Context }));
    }
}
