using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using Maple2.Server.Game.Trigger.Helpers;
using Maple2.Server.Tests.Ingest;
using Maple2.Server.Game.Util;
using Maple2.Tools;

namespace Maple2.Server.Tests.Game;

// The GM test triggers (trigger load <name>): the name check, the failures that start nothing, and the shipped scripts.
public class TestTriggersTests {
    private string dir = null!;

    [SetUp]
    public void SetUp() {
        dir = Path.Combine(Path.GetTempPath(), "testtriggers-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
    }

    [TearDown]
    public void TearDown() {
        Directory.Delete(dir, true);
    }

    [TestCase("gravity")]
    [TestCase("a_1")]
    public void ValidName(string name) {
        Assert.That(TestTriggers.IsValidName(name), Is.True);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("../gravity")]
    [TestCase("..")]
    [TestCase("a/b")]
    [TestCase("a\\b")]
    [TestCase("a.b")]
    [TestCase("Gravity")]
    [TestCase("a b")]
    public void InvalidName_IsRejectedBeforeAnyRead(string? name) {
        Assert.That(TestTriggers.IsValidName(name), Is.False);
        System.IO.File.WriteAllText(Path.Combine(dir, "x.xml"), "<ms2><state name=\"a\" /></ms2>");
        Assert.That(TestTriggers.Load(Path.Combine(dir, "sub"), name!, "02000001_bf", out string error), Is.Null);
        Assert.That(error, Does.StartWith("Invalid"));
    }

    [Test]
    public void MissingFile_StartsNothing() {
        Assert.That(TestTriggers.Load(dir, "nothing", "02000001_bf", out string error), Is.Null);
        Assert.That(error, Does.StartWith("No test trigger"));
    }

    [Test]
    public void BrokenXml_StartsNothing() {
        System.IO.File.WriteAllText(Path.Combine(dir, "broken.xml"), "<ms2><state name=\"a\">");
        Assert.That(TestTriggers.Load(dir, "broken", "02000001_bf", out string error), Is.Null);
        Assert.That(error, Does.Contain("does not parse"));
    }

    [Test]
    public void WrongRoot_StartsNothing() {
        System.IO.File.WriteAllText(Path.Combine(dir, "root.xml"), "<trigger><state name=\"a\" /></trigger>");
        Assert.That(TestTriggers.Load(dir, "root", "02000001_bf", out string error), Is.Null);
        Assert.That(error, Does.Contain("does not parse"));
    }

    [Test]
    public void NoStates_StartsNothing() {
        System.IO.File.WriteAllText(Path.Combine(dir, "empty.xml"), "<ms2></ms2>");
        Assert.That(TestTriggers.Load(dir, "empty", "02000001_bf", out string error), Is.Null);
        Assert.That(error, Does.Contain("no states"));
    }

    // gravity.xml: six states, each sets gravity once, and the wait_tick chain walks them in order to the last one.
    [Test]
    public void Gravity_ParsesEveryElement_AndWalksTheValues() {
        string path = Path.Combine(TestTriggers.Dir, "gravity.xml");
        Assert.That(System.IO.File.Exists(path), Is.True, path);
        Trigger? trigger = TestTriggers.Load(TestTriggers.Dir, "gravity", "02000001_bf", out string error);
        Assert.That(trigger, Is.Not.Null, error);

        var document = new XmlDocument();
        document.Load(path);
        Assert.That(trigger!.States.Sum(state => state.Enter?.Actions.Count ?? 0), Is.EqualTo(document.SelectNodes("//action")!.Count));
        Assert.That(trigger.States.Sum(state => state.Conditions.Count), Is.EqualTo(document.SelectNodes("//condition")!.Count));

        Assert.That(trigger.States.Select(state => state.Name), Is.EqualTo(new[] {
            "gravity_37", "gravity_9_8", "gravity_up_55", "gravity_0", "gravity_32", "gravity_end",
        }));
        foreach (Trigger.State state in trigger.States) {
            Assert.That(state.Enter!.Actions.Single(), Is.InstanceOf<Trigger.SetGravity>());
        }
        for (int i = 0; i + 1 < trigger.States.Count; i++) {
            ICondition wait = trigger.States[i].Conditions.Single();
            Assert.That(wait, Is.InstanceOf<Trigger.WaitTick>());
            Assert.That(wait.NextState, Is.EqualTo(trigger.States[i + 1].Name));
        }
        Assert.That(trigger.States[^1].Conditions, Is.Empty);
    }

    // What each test trigger file does and where: the maps it is meant for (xblock names), the actions it uses, and the ids of
    // the trigger objects of those maps it names (the cameras, actors, meshes, breakables and trigger boxes).
    public record Spec(string File, string[] Maps, string[] Actions, int[] Cameras, int[] Actors, int[] Breakables, int[] Boxes) {
        public override string ToString() => File;
    }

    private static readonly int[] None = [];

    public static readonly Spec[] Specs = [
        new("gravity", ["02000001_tw_tria"], ["set_gravity"], None, None, None, None),
        new("camera_path", ["84000006_wd"], ["set_cinematic_ui", "visible_my_pc", "select_camera_path", "reset_camera"], [5001, 5002, 5003, 5004], None, None, None),
        new("camera_select", ["02000066_bf"], ["select_camera", "set_cinematic_ui"], [300], None, None, None),
        new("minimap_flags", ["66000004_gd", "65000003_bd"], ["set_actor"], None, [3101, 3102, 3103], None, None),
        new("breakable", ["52000073_qd"], ["set_breakable", "set_visible_breakable_object"], None, None, [4000], None),
        new("look_center_camera", ["02200001_dg"], ["look_center_camera_setting", "look_center_camera_on_off", "look_center_camera_radian"], None, None, None, [1000, 5002]),
        new("lock_my_pc", ["02000543_bf"], ["lock_my_pc", "reset_camera"], None, None, None, None),
        new("pc_rotation", ["51000004_dg"], ["set_pc_rotation"], None, None, None, None),
        new("visible_ui", ["52000193_qd"], ["set_visible_ui"], None, None, None, None),
    ];

    // The files that name trigger objects (gravity runs on any field).
    public static readonly Spec[] ObjectSpecs = Specs.Where(spec => spec.Cameras.Length + spec.Actors.Length + spec.Breakables.Length + spec.Boxes.Length > 0).ToArray();

    // The maps of a spec a data pack does not hold, by pack (the LOCALE of the run). Any other missing map fails.
    private static readonly Dictionary<string, string[]> AbsentMaps = new() {
        // The look center camera dungeon is in the KR pack only.
        ["NA"] = ["02200001_dg"],
    };

    private static string[] AbsentIn(string? locale) => locale != null && AbsentMaps.TryGetValue(locale.ToUpperInvariant(), out string[]? absent) ? absent : [];

    [Test]
    public void EveryTestTriggerFileHasASpec() {
        string[] files = Directory.GetFiles(TestTriggers.Dir, "*.xml").Select(Path.GetFileNameWithoutExtension).Order().ToArray()!;
        Assert.That(files, Is.EqualTo(Specs.Select(spec => spec.File).Order().ToArray()));
        foreach (Spec spec in Specs) {
            Assert.That(TestTriggers.IsValidName(spec.File), Is.True, spec.File);
        }
    }

    // Every element of the file reads (an action or condition the runtime does not know, or whose attributes do not read,
    // is left out of the parsed script, so the counts differ), the actions are the ones the spec names, and the wait_tick
    // chain walks every state in order to the last, which has no condition.
    [TestCaseSource(nameof(Specs))]
    public void File_ParsesEveryElement_UsesItsActions_AndChainsToTheEnd(Spec spec) {
        string path = Path.Combine(TestTriggers.Dir, spec.File + ".xml");
        Assert.That(System.IO.File.Exists(path), Is.True, path);
        Trigger? trigger = TestTriggers.Load(TestTriggers.Dir, spec.File, spec.Maps[0], out string error);
        Assert.That(trigger, Is.Not.Null, error);

        var document = new XmlDocument();
        document.Load(path);
        Assert.That(trigger!.States.Sum(state => state.Enter?.Actions.Count ?? 0), Is.EqualTo(document.SelectNodes("//action")!.Count));
        Assert.That(trigger.States.Sum(state => state.Conditions.Count), Is.EqualTo(document.SelectNodes("//condition")!.Count));
        Assert.That(document.SelectNodes("//state")!.Count, Is.EqualTo(trigger.States.Count));

        var used = document.SelectNodes("//action")!.Cast<XmlNode>().Select(node => node.Attributes!["name"]!.Value).Distinct().Order().ToArray();
        Assert.That(used, Is.EqualTo(spec.Actions.Order().ToArray()));
        Assert.That(document.SelectNodes("//condition")!.Cast<XmlNode>().Select(node => node.Attributes!["name"]!.Value).Distinct(), Is.EqualTo(new[] { "wait_tick" }).Or.Empty);

        Assert.That(trigger.States.Select(state => state.Name).Distinct().Count(), Is.EqualTo(trigger.States.Count));

        // A misspelled attribute reads as 0, false or empty and still counts as parsed: every attribute must be one the
        // runtime's mapping of that action or condition reads.
        foreach (XmlNode node in document.SelectNodes("//action|//condition")!) {
            string name = node.Attributes!["name"]!.Value;
            string entry = MappingEntry(node.Name == "action" ? "ActionMap" : "ConditionMap", name);
            foreach (XmlAttribute attribute in node.Attributes!) {
                if (attribute.Name == "name") continue;
                Assert.That(entry, Does.Contain($"attrs?[\"{attribute.Name}\"]"), $"{spec.File}: {name} does not read {attribute.Name}");
            }
        }
        for (int i = 0; i + 1 < trigger.States.Count; i++) {
            ICondition wait = trigger.States[i].Conditions.Single();
            Assert.That(wait, Is.InstanceOf<Trigger.WaitTick>(), trigger.States[i].Name);
            Assert.That(wait.NextState, Is.EqualTo(trigger.States[i + 1].Name));
        }
        Assert.That(trigger.States[^1].Conditions, Is.Empty);
    }

    // The source of the runtime's mapping entry for one action or condition name, from its key to the next entry.
    private static readonly string MappingSource = System.IO.File.ReadAllText(Path.Combine(Paths.SOLUTION_DIR, "Maple2.Server.Game", "Trigger", "Helpers", "TriggerFunctionMapping.cs"));

    private static string MappingEntry(string map, string name) {
        int from = MappingSource.IndexOf($" {map} = ", StringComparison.Ordinal);
        Assert.That(from, Is.GreaterThanOrEqualTo(0), map);
        int start = MappingSource.IndexOf($"{{ \"{name}\", attrs =>", from, StringComparison.Ordinal);
        int close = MappingSource.IndexOf("\n    };", from, StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0).And.LessThan(close), $"{map} has no {name}");
        int next = MappingSource.IndexOf("\n        { \"", start, StringComparison.Ordinal);
        return MappingSource[start..(next < 0 ? close : Math.Min(next, close))];
    }

    // Every map a spec names is in the data pack (MS2_DATA_FOLDER, KR or NA), but the ones named absent for its LOCALE.
    [TestCaseSource(nameof(Specs))]
    public void File_MapsAreInThePack(Spec spec) {
        IReadOnlyDictionary<string, MapXBlockCensus.Map>? maps = MapXBlockCensus.Maps();
        if (maps == null) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a client Data folder with Resource/Exported.m2d");
        }
        string[] absent = AbsentIn(Environment.GetEnvironmentVariable("LOCALE"));
        foreach (string map in spec.Maps) {
            Assert.That(maps!.ContainsKey(map), Is.Not.EqualTo(absent.Contains(map)), $"{spec.File}: {map} " + (absent.Contains(map) ? "is named absent but is in the pack" : "is not in the pack"));
        }
    }

    // Each file's trigger objects exist on the maps it names: the ids are read from the xblock of the data pack. A map
    // named absent for the LOCALE of the run is skipped, and a file whose maps are all absent is ignored by name.
    [TestCaseSource(nameof(ObjectSpecs))]
    public void File_NamesObjectsOfItsMaps(Spec spec) {
        IReadOnlyDictionary<string, MapXBlockCensus.Map>? maps = MapXBlockCensus.Maps();
        if (maps == null) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a client Data folder with Resource/Exported.m2d");
        }
        string? locale = Environment.GetEnvironmentVariable("LOCALE");
        string[] present = spec.Maps.Except(AbsentIn(locale)).ToArray();
        if (present.Length == 0) {
            Assert.Ignore($"{string.Join(", ", spec.Maps)} not in the {locale} pack (named absent)");
        }
        foreach (string xblock in present) {
            Assert.That(maps!.ContainsKey(xblock), Is.True, $"{spec.File}: {xblock} is not in the pack");
            MapXBlockCensus.Map map = maps![xblock];
            Assert.That(spec.Cameras.Except(map.Triggers.Cameras), Is.Empty, $"{spec.File}: cameras missing on {xblock}");
            Assert.That(spec.Actors.Except(map.Triggers.Actors), Is.Empty, $"{spec.File}: actors missing on {xblock}");
            Assert.That(spec.Breakables.Except(map.Triggers.Breakables), Is.Empty, $"{spec.File}: breakables missing on {xblock}");
            Assert.That(spec.Boxes.Except(map.Boxes), Is.Empty, $"{spec.File}: boxes missing on {xblock}");
        }
    }
}
