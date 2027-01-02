using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The skills a server pack changes: how they are found, what is refused and with which words, and how a change of the
// played client lies over a row. Synthetic packs.
[NonParallelizable]
public class PackSkillsTests {
    private const string Feature = "<ms2><feature name=\"On\" KR=\"1\"/><feature name=\"Off\" KR=\"9\"/></ms2>";
    private const string Setting = "<ms2><setting type=\"Live\" KR=\"2\"/></ms2>";

    // Two skills of the game: one that stands, one that leaps.
    private const string Stands = """
        <ms2><basic><kinds type="0" continueSkill="0"/><stateAttr battle="1"/><ui attackType="1"/></basic>
        <level value="1"><beginCondition cooldownTime="5" probability="1"/><consume hpRate="0"/><motion><motionProperty sequenceName="Attack_A" sequenceSpeed="1" loopCount="3"/>
        <attack point="p1" targetCount="8"><rangeProperty rangeType="box" distance="450" rangeOffset="0,0,50"/><damageProperty count="1" rate="2.5" pushUpDistance="1200"/></attack></motion></level></ms2>
        """;
    private const string Leaps = """
        <ms2><basic><kinds type="0"/></basic>
        <level value="1"><beginCondition cooldownTime="10"/><motion><motionProperty sequenceName="Leap_A" movedistance="600" moveangle="0"/></motion></level>
        <level value="2"><beginCondition cooldownTime="9"/><motion><motionProperty sequenceName="Leap_A" movedistance="450"/></motion></level></ms2>
        """;
    private const string Played = """
        <ms2><skill id="101"><basic><kinds element="1"/><autoTargeting autoTargetUseMove="1" autoTargetingMaxDistance="300"/></basic><level value="1" cooldown="5000"><motion sequenceName="Attack_A" loopCount="2"><attack point="p1"><damage rate="2"/></attack></motion></level></skill>
        <skill id="102"><basic><kinds element="2"/><push back="5" up="0"/></basic><level value="1" cooldown="1000"/><level value="2" cooldown="900"/></skill></ms2>
        """;

    private string root = null!;
    private Dictionary<string, int> features = null!;

    [SetUp]
    public void SetUp() {
        root = Directory.CreateTempSubdirectory("ms2-pack-skills-test-").FullName;
        features = FeatureLocaleFilter.Features;
    }

    [TearDown]
    public void TearDown() {
        FeatureLocaleFilter.Features = features;
        Directory.Delete(root, true);
    }

    private string Pack(string folder, params (string Name, string Text)[] files) {
        string dir = Path.Combine(root, folder), loose = Path.Combine(root, folder + "-files");
        Directory.CreateDirectory(dir);
        var all = new Dictionary<string, string>();
        foreach ((string name, string text) in files.Concat([("table/feature.xml", Feature), ("table/feature_setting.xml", Setting)])) {
            string path = Path.Combine(loose, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllText(path, text);
            all[name] = path;
        }
        string pack = Path.Combine(dir, "Xml.m2d");
        PlayedClientOverlay.Create(all, pack);
        return pack;
    }

    private string Stock() => Pack("stock", ("skill/0/1.xml", Stands), ("skill/0/2.xml", Leaps));

    private (PackSkills? Skills, string Problems) Read(string data, Dictionary<string, string> settings, string? played = null, params string[] replaced) {
        var problems = new List<string>();
        PackSkills? skills = PackSkills.Read(data, played, replaced, "KR", "Live", name => settings.GetValueOrDefault(name), problems);
        return (skills, string.Join("\n", problems));
    }

    private (PackSkills? Skills, string Problems) ReadData(params (string Name, string Text)[] files) {
        string stock = Stock();
        return Read(Pack("changed", files), new Dictionary<string, string> { [UnchangedPack.DataOption] = Path.GetDirectoryName(stock)! });
    }

    private (PackSkills? Skills, string Problems) ReadPlayed(string changed, params string[] replaced) {
        string played = Pack("played-stock", ("skilldata/000.xml", Played));
        return Read(Stock(), new Dictionary<string, string> { [UnchangedPack.PlayedOption] = played }, Pack("played", ("skilldata/000.xml", changed)), replaced);
    }

    [Test]
    public void NoPackAndNoSetting_NothingIsCompared() {
        (PackSkills? skills, string problems) = Read(Stock(), []);
        Assert.That(skills, Is.Null);
        Assert.That(problems, Is.Empty);
    }

    [Test]
    public void TheGamesOwnData_HasNoChangedSkill() {
        (PackSkills? skills, string problems) = ReadData(("skill/0/1.xml", Stands), ("skill/0/2.xml", Leaps));
        Assert.That(skills, Is.Null);
        Assert.That(problems, Is.Empty);
    }

    [Test]
    public void ChangedAndNewSkills_AreTaken() {
        (PackSkills? skills, string problems) = ReadData(
            ("skill/0/1.xml", Stands.Replace("rate=\"2.5\"", "rate=\"1.5\"").Replace("cooldownTime=\"5\"", "cooldownTime=\"8\"")),
            ("skill/0/2.xml", Leaps.Replace("cooldownTime=\"10\"", "cooldownTime=\"3\"")),
            ("skill/0/3.xml", Stands.Replace("loopCount=\"3\"", "loopCount=\"1\"").Replace("pushUpDistance=\"1200\"", "pushUpDistance=\"800\"")));
        Assert.That(problems, Is.Empty);
        Assert.That(skills!.ToString(), Does.Contain("3 in the data folder (1 new)"));
    }

    // Each names the file, the skill, the level, the value and the reason.
    [TestCase("rate=\"2.5\"", "rate=\"2.6\"", "skill/0/1.xml: skill 1: level 1: motion/attack/damageProperty@rate '2.6': the game's skills have 0 to 2.5 there")]
    [TestCase("rate=\"2.5\"", "rate=\"much\"", "motion/attack/damageProperty@rate 'much': 'much' is no number")]
    [TestCase("rate=\"2.5\"", "rate=\"NaN\"", "'NaN' is no number")]
    [TestCase("rate=\"2.5\"", "rate=\"-1\"", "the game's skills have 0 to 2.5 there")]
    [TestCase("rate=\"2.5\"", "rate=\"1,2\"", "one number belongs there")]
    [TestCase("rangeOffset=\"0,0,50\"", "rangeOffset=\"0,50\"", "three numbers belong there")]
    [TestCase("rangeType=\"box\"", "rangeType=\"star\"", "rangeProperty@rangeType 'star': not one of box")]
    [TestCase("targetCount=\"8\"", "targets=\"8\"", "motion/attack@targets: the game's skills have no such attribute there")]
    [TestCase("<consume hpRate=\"0\"/>", "<eats/>", "level 1: <eats>: the game's skills have no such element there")]
    [TestCase("level value=\"1\"", "level value=\"400\"", "@value '400'")]
    [TestCase("level value=\"1\"", "level value=\"1.5\"", "'1.5' is no level")]
    [TestCase("</ms2>", "", "skill/0/1.xml: skill 1: no XML")]
    public void AValueOutsideTheGames_IsRefused(string from, string to, string expected) {
        (_, string problems) = ReadData(("skill/0/1.xml", Stands.Replace(from, to)), ("skill/0/2.xml", Leaps));
        Assert.That(problems, Does.Contain(expected));
    }

    // Also where the value is one that another of the game's skills has.
    [TestCase("movedistance=\"600\"", "movedistance=\"450\"")]
    [TestCase("moveangle=\"0\"", "moveangle=\"90\"")]
    [TestCase("movedistance=\"600\"", "")]
    [TestCase("value=\"2\"", "value=\"1\"")]
    public void AnotherWayOfTheCaster_IsRefused(string from, string to) {
        (_, string problems) = ReadData(("skill/0/1.xml", Stands), ("skill/0/2.xml", Leaps.Replace(from, to)));
        Assert.That(problems, Does.Contain("may not change how a skill moves its caster"));
    }

    [Test]
    public void ANewSkillThatMoves_IsRefused_ANewLevelMayGoAsItsSkillDoes() {
        (_, string moved) = ReadData(("skill/0/1.xml", Stands), ("skill/0/2.xml", Leaps), ("skill/0/3.xml", Leaps));
        Assert.That(moved, Does.Contain("skill/0/3.xml: skill 3: level 1: a new skill that moves its caster"));
        string level = Leaps.Replace("</ms2>", Leaps[Leaps.IndexOf("<level value=\"2\"", StringComparison.Ordinal)..].Replace("value=\"2\"", "value=\"3\""));
        (PackSkills? skills, string problems) = ReadData(("skill/0/1.xml", Stands), ("skill/0/2.xml", level));
        Assert.That(problems, Is.Empty);
        Assert.That(skills, Is.Not.Null);
    }

    [Test]
    public void HowFarAKilledNpcFlies_IsNoMoveOfTheCaster() {
        const string throwing = "<push back=\"150\" up=\"0\"/>";
        string stock = Stands.Replace("<motion>", throwing + "<motion>").Replace("1200", "800");
        Pack("stock", ("skill/0/1.xml", stock), ("skill/0/2.xml", Leaps));
        string changed = Pack("changed", ("skill/0/1.xml", stock.Replace("150", "100")), ("skill/0/2.xml", Leaps), ("skill/0/3.xml", stock));
        (PackSkills? skills, string problems) = Read(changed, new() { [UnchangedPack.DataOption] = Path.Combine(root, "stock") });
        Assert.That(problems, Is.Empty);
        Assert.That(skills!.ToString(), Does.Contain("2 in the data folder (1 new)"));
    }

    [Test]
    public void AThrowHigherThanAPlayerMayRise_IsTheGamesOwnOnly() {
        (_, string same) = ReadData(("skill/0/1.xml", Stands.Replace("rate=\"2.5\"", "rate=\"1\"")), ("skill/0/2.xml", Leaps));
        Assert.That(same, Is.Empty);
        (_, string higher) = ReadData(("skill/0/1.xml", Stands), ("skill/0/2.xml", Leaps), ("skill/0/3.xml", Stands));
        Assert.That(higher, Does.Contain("skill 3: level 1: motion/attack/damageProperty@pushUpDistance '1200': throws its target higher than 900"));
    }

    [Test]
    public void ALevelForNoFeatureOfThisServer_IsSaid() {
        (_, string problems) = ReadData(("skill/0/1.xml", Stands.Replace("<level ", "<level feature=\"Off\" ")), ("skill/0/2.xml", Leaps));
        Assert.That(problems, Does.Contain("it has no level for this server's features and locale"));
    }

    [Test]
    public void ABadFileName_IsSaid() {
        (_, string problems) = ReadData(("skill/0/1.xml", Stands), ("skill/0/2.xml", Leaps), ("skill/0/new.xml", Stands));
        Assert.That(problems, Is.EqualTo("skill/0/new.xml: the file's name is no skill id"));
    }

    [Test]
    public void ManyProblems_AreCut() {
        (_, string problems) = ReadData(Enumerable.Range(10, 40).Select(id => ($"skill/0/{id}.xml", Leaps)).ToArray());
        Assert.That(problems.Split('\n'), Has.Length.EqualTo(21));
        Assert.That(problems, Does.EndWith("and 60 more"));
    }

    [Test]
    public void ThePlayedClientsSkill_IsCheckedTheSameWay() {
        Assert.That(ReadPlayed(Played.Replace("rate=\"2\"", "rate=\"9\"")).Problems,
            Is.EqualTo("skilldata/000.xml: skill 101: level 1: motion/attack/damage@rate '9': the game's skills have 0 to 2 there"));
        Assert.That(ReadPlayed(Played.Replace("back=\"5\"", "back=\"3\"")).Problems, Is.Empty);
        Assert.That(ReadPlayed(Played.Replace("MaxDistance=\"300\"", "MaxDistance=\"200\"")).Problems, Does.Contain("skill 101: a server pack may not change how"));
        Assert.That(ReadPlayed(Played.Replace("id=\"102\"", "id=\"-7\"")).Problems, Does.Contain("skill '-7': this is no skill id"));
    }

    [Test]
    public void AFileOfTheOverlayFolders_IsNoChangeOfThePack() {
        (PackSkills? skills, string problems) = ReadPlayed(Played.Replace("rate=\"2\"", "rate=\"9\""), "SkillData/000.xml");
        Assert.That(skills, Is.Null);
        Assert.That(problems, Is.Empty);
    }

    [Test]
    public void ThePlayedClientsChange_LiesOverTheRow() {
        (PackSkills? skills, string problems) = ReadPlayed(Played.Replace("rate=\"2\"", "rate=\"1\"").Replace("cooldown=\"900\"", "cooldown=\"700\"")
            .Replace("<level value=\"1\" cooldown=\"1000\"/>", string.Empty).Replace("element=\"1\"", "element=\"2\""));
        Assert.That(problems, Is.Empty);
        Assert.That(skills!.ToString(), Does.Contain("2 in the played client (0 new, 0 taken out)"));

        var built = new System.Xml.XmlDocument();
        built.LoadXml(Played);
        var first = (System.Xml.XmlElement) built.SelectSingleNode("ms2/skill[@id='101']")!;
        // What only the data folder has: the client's file says nothing of it.
        SkillMetadataLevel level = PlayedClientSkills.BuildLevel(first, first["level"]!) with { Recovery = new SkillMetadataRecovery(7, 0.5f) };
        SkillMetadataProperty property = PlayedClientSkills.BuildProperty(first, 1) with { Emotion = "Smile" };
        SkillMetadataState state = PlayedClientSkills.BuildState(101, first);
        var levels = new Dictionary<short, SkillMetadataLevel> { [1] = level };
        Assert.That(skills.Lay(101, ref property, ref state, levels), Is.True);

        Assert.That(property.Element, Is.EqualTo((Element) 2));
        Assert.That(property.Emotion, Is.EqualTo("Smile"));
        Assert.That(levels[1].Motions[0].Attacks[0].Damage.Rate, Is.EqualTo(1f));
        Assert.That(levels[1].Recovery.SpValue, Is.EqualTo(7));
        Assert.That(levels[1].Condition.CooldownTime, Is.EqualTo(5f));

        // A level the pack took out is gone, the other has its new cooldown.
        var second = (System.Xml.XmlElement) built.SelectSingleNode("ms2/skill[@id='102']")!;
        System.Xml.XmlElement[] own = second.ChildNodes.OfType<System.Xml.XmlElement>().Where(child => child.Name == "level").ToArray();
        levels = new Dictionary<short, SkillMetadataLevel> { [1] = PlayedClientSkills.BuildLevel(second, own[0]), [2] = PlayedClientSkills.BuildLevel(second, own[1]) };
        Assert.That(skills.Lay(102, ref property, ref state, levels), Is.True);
        Assert.That(levels.Keys, Is.EqualTo(new short[] { 2 }));
        Assert.That(levels[2].Condition.CooldownTime, Is.EqualTo(0.7f));
    }

    [Test]
    public void ASkillTakenOut_IsSaid() {
        int from = Played.IndexOf("<skill id=\"102\"", StringComparison.Ordinal);
        (PackSkills? skills, _) = ReadPlayed(Played[..from] + "</ms2>");
        SkillMetadataProperty property = null!;
        SkillMetadataState state = null!;
        Assert.That(skills!.Lay(102, ref property, ref state, []), Is.False);
        Assert.That(skills.Lay(101, ref property, ref state, []), Is.True);
    }

    // A folder as the tool's merge writes it: its own Xml.m2d, all else links to the game's folder.
    private string Merged(string rate) {
        if (OperatingSystem.IsWindows()) {
            Assert.Ignore("links need rights there");
        }
        string merged = Pack("merged", ("skill/0/1.xml", Stands.Replace("rate=\"2.5\"", $"rate=\"{rate}\"")), ("skill/0/2.xml", Leaps));
        System.IO.File.WriteAllText(Path.Combine(root, "stock", "Server.m2d"), "");
        System.IO.File.CreateSymbolicLink(Path.Combine(root, "merged", "Server.m2d"), Path.Combine(root, "stock", "Server.m2d"));
        return merged;
    }

    private static Dictionary<string, string> With(string option, string value) => new() { [option] = value };

    [Test]
    public void WithAPack_TheGamesFileIsFoundByTheLinksBesideIt() {
        string stock = Stock(), merged = Merged("9");
        Dictionary<string, string> settings = With("DATA_PACK", BuiltPack("skill/0/1.xml"));
        Assert.That(Read(merged, settings).Problems, Does.Contain("the game's skills have 0 to 2.5 there"));
        Assert.That(Read(stock, settings).Problems, Does.Contain("DATA_PACK changes skill files, and nothing leads from")
            .And.Contain("import the folder that the tool's merge wrote").And.Contain("set MS2_DATA_FOLDER_UNCHANGED to"));
        Assert.That(Read(stock, With("DATA_PACK", BuiltPack("itemdata/1.xml"))).Problems, Is.Empty);
    }

    // A new skill goes into a pack as a whole file, not as rows.
    [Test]
    public void WithAPackOfWholeFiles_TheGamesOwnDataIsRefusedToo() {
        string stock = Stock();
        Assert.That(Read(stock, With("DATA_PACK", BuiltPack("skill/99/99990001.xml", true))).Problems, Does.Contain("DATA_PACK changes skill files"));
        Assert.That(Read(stock, With("DATA_PACK", BuiltPack("item/99/99990001.xml", true))).Problems, Is.Empty);
    }

    [Test]
    public void AMergedFileBehindALink_IsCheckedLikeTheFile() {
        Stock();
        string merged = Merged("9");
        string folder = Path.Combine(root, "link"), file = Path.Combine(root, "files", "Xml.m2d");
        Directory.CreateSymbolicLink(folder, Path.Combine(root, "merged"));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        System.IO.File.CreateSymbolicLink(file, merged);
        System.IO.File.CreateSymbolicLink(Path.ChangeExtension(file, ".m2h"), Path.ChangeExtension(merged, ".m2h"));
        Dictionary<string, string> settings = With("DATA_PACK", BuiltPack("skill/0/1.xml"));
        Assert.That(Read(Path.Combine(folder, "Xml.m2d"), settings).Problems, Does.Contain("the game's skills have 0 to 2.5 there"));
        Assert.That(Read(file, settings).Problems, Does.Contain("the game's skills have 0 to 2.5 there"));
    }

    [Test]
    public void WithoutAPack_AChangedCopyStopsTheImport_AndEveryWayOutIsNamed() {
        string stock = Path.GetDirectoryName(Stock())!, merged = Merged("2"), own = Path.GetDirectoryName(merged)!;
        (PackSkills? skills, string problems) = Read(merged, []);
        Assert.That(skills, Is.Null);
        Assert.That(problems, Does.Contain("has 1 skill files that").And.Contain("set DATA_PACK to")
            .And.Contain($"MS2_DATA_FOLDER_UNCHANGED={stock}.").And.EndWith($"MS2_DATA_FOLDER_UNCHANGED={own}"));

        // Each way out: the pack, the folder without the changes, and the folder itself.
        foreach ((Dictionary<string, string> settings, bool found) in new[] {
                     (With("DATA_PACK", BuiltPack("skill/0/1.xml")), true), (With(UnchangedPack.DataOption, stock), true), (With(UnchangedPack.DataOption, own), false) }) {
            (skills, problems) = Read(merged, settings);
            Assert.That(problems, Is.Empty);
            Assert.That(skills != null, Is.EqualTo(found));
        }
    }

    [Test]
    public void WithoutAPack_LinksBesideTheSameSkills_AreNoProblem() {
        Stock();
        Assert.That(Read(Merged("2.5"), []).Problems, Is.Empty);
    }

    // A data folder may have its models linked from a client whose own Xml.m2d is laid out quite otherwise.
    [Test]
    public void ALinkToAPackOfOtherFiles_IsNotTheGamesOwn() {
        string data = Path.GetDirectoryName(Pack("data", ("skill/0/1.xml", Stands), ("skill/0/2.xml", Leaps), ("item/1/00/10000001.xml", "<ms2/>")))!;
        Pack("client", ("skilldata/000.xml", Played), ("itemdata/100.xml", "<ms2/>"), ("itemdata/101.xml", "<ms2/>"));
        Directory.CreateDirectory(Path.Combine(root, "client", "Resource"));
        Directory.CreateSymbolicLink(Path.Combine(data, "Resource"), Path.Combine(root, "client", "Resource"));
        Assert.That(Read(Path.Combine(data, "Xml.m2d"), []), Is.EqualTo(((PackSkills?) null, "")));
        Assert.That(Read(Path.Combine(data, "Xml.m2d"), With("DATA_PACK", BuiltPack("skill/0/1.xml"))).Problems, Does.Contain("nothing leads from"));
    }

    // The folder has links to two versions: with the skills of one of them nothing was changed.
    [Test]
    public void LinksToTwoFolders_AskWhichIsTheGames() {
        Stock();
        string merged = Merged("2"), other = Pack("other", ("skill/0/1.xml", Stands), ("skill/0/2.xml", Leaps));
        System.IO.File.WriteAllText(Path.Combine(root, "other", "Exported.m2d"), "");
        System.IO.File.CreateSymbolicLink(Path.Combine(root, "merged", "Exported.m2d"), Path.Combine(root, "other", "Exported.m2d"));
        Assert.That(Read(merged, With("DATA_PACK", BuiltPack("skill/0/1.xml"))).Problems, Does.Contain("lead to more than one").And.Contain(other));
        Assert.That(Read(merged, []).Problems, Does.Contain("has 1 skill files that"));
        Pack("other", ("skill/0/1.xml", Stands.Replace("rate=\"2.5\"", "rate=\"2\"")), ("skill/0/2.xml", Leaps));
        Assert.That(Read(merged, []).Problems, Is.Empty);
    }

    [Test]
    public void OnlyTheDataFoldersFileChanged_IsSaid_WithAPlayedClient() {
        Stock();
        string changed = Pack("changed", ("skill/0/1.xml", Stands.Replace("rate=\"2.5\"", "rate=\"2\"")), ("skill/0/2.xml", Leaps));
        string played = Pack("played", ("skilldata/0.xml", Played));
        string? Setting(string name) => name == UnchangedPack.DataOption ? Path.Combine(root, "stock") : name == UnchangedPack.PlayedOption ? played : null;
        Assert.That(PackSkills.Read(changed, played, [], "KR", "Live", Setting, [])!.ToString(), Does.Contain("of skill 1 only the data folder's file is changed"));
        Assert.That(PackSkills.Read(changed, null, [], "KR", "Live", Setting, [])!.ToString(), Does.Not.Contain("only the data folder's file"));
    }

    private string BuiltPack(string changed, bool whole = false) {
        string dir = Path.Combine(root, "pack-" + Path.GetFileName(Path.GetDirectoryName(changed)) + changed.Length + whole), hash = new('a', 64);
        Directory.CreateDirectory(Path.Combine(dir, "files"));
        string file = whole ? $"\"archive\":\"Xml\",\"entry\":\"{changed}\"" : "\"rows\":true";
        System.IO.File.WriteAllText(Path.Combine(dir, "list.json"), $$"""{"format":1,"files":[{"sha256":"{{hash}}","size":1,{{file}}}]}""");
        System.IO.File.WriteAllText(Path.Combine(dir, "files", hash), whole ? "<ms2/>" : $$"""{"changes":[{"file":"{{changed}}","set":{} } ] }""");
        return dir;
    }
}
