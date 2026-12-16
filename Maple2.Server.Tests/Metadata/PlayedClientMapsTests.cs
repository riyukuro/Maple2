using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Xml;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Metadata;

// MS2_PLAYED_CLIENT_XML: which maps the played client's field table marks as not loadable.
public class PlayedClientMapsTests {
    // The client's choice of two available environments (CFeatureManager::SelectFeatureElement), with Live at level 2
    // and Test at level 1 for the tests.
    private static XmlElement Select(XmlElement a, XmlElement b) =>
        Maple2.File.Ingest.Utils.PlayedNpcStats.SelectFeatureElement(a, b, feature => feature switch { "Live" => 2, "Test" => 1, _ => 0 }, "KR");

    // Of two available environments the client keeps the first on a tie and the higher feature level otherwise, not
    // the last: 900006 is 0 and 1 (the first, 0, is kept), 900007 is Live 0 then Test 1 (Live is kept).
    [Test]
    public void FieldFlags_TakeTheEnvironmentTheClientSelects() {
        XmlDocument table = Table("""
            <fieldData id="900006"><environment><ui useEPSkill="0" /><property skillUseDisable="2" /></environment><environment><ui useEPSkill="1" /><property skillUseDisable="1" /></environment></fieldData>
            <fieldData id="900007"><environment feature="Live"><ui useEPSkill="0" /><property skillUseDisable="2" /></environment><environment feature="Test"><ui useEPSkill="1" /><property skillUseDisable="1" /></environment></fieldData>
            """);
        Dictionary<int, bool> flags = PlayedClientMaps.UseEpSkill(table, _ => true, Select);
        Dictionary<int, int[]> lists = PlayedClientMaps.SkillUseDisable(table, _ => true, Select);

        Assert.That(flags[900006], Is.False);
        Assert.That(flags[900007], Is.False);
        Assert.That(lists[900006], Is.EqualTo(new[] { 2 }));
        Assert.That(lists[900007], Is.EqualTo(new[] { 2 }));
    }

    // A played-only map is read from the environment the client keeps, not the parser's last one; a row with none
    // available is left out.
    [Test]
    public void Environments_TakeTheEnvironmentTheClientSelects() {
        XmlDocument table = Table("""
            <fieldData id="900007"><environment feature="Live"><ui useEPSkill="0" /></environment><environment feature="Test"><ui useEPSkill="1" /></environment></fieldData>
            <fieldData id="900008"><environment feature="Off"><ui useEPSkill="1" /></environment></fieldData>
            """);
        Dictionary<int, XmlElement> environments = PlayedClientMaps.Environments(table, environment => environment.GetAttribute("feature") != "Off", Select);

        Assert.That(environments.Keys, Is.EquivalentTo(new[] { 900007 }));
        Assert.That(environments[900007].GetAttribute("feature"), Is.EqualTo("Live"));
    }

    private static XmlDocument Table(string rows) {
        var document = new XmlDocument();
        document.LoadXml($"<ms2>{rows}</ms2>");
        return document;
    }

    [Test]
    public void Missing_IsTheRowsWithoutAnXBlockName() {
        XmlDocument table = Table("""
            <fieldData id="900001"><environment><xblock name="900001_AA" /><bgm id="1" /></environment></fieldData>
            <fieldData id="900002" />
            <fieldData id="900003"><environment><bgm id="1" /></environment></fieldData>
            <fieldData id="900004"><environment><xblock name="" /></environment></fieldData>
            <fieldData id="900005"><environment feature="A"><bgm id="1" /></environment><environment feature="B"><xblock name="900005_AA" /></environment></fieldData>
            <fieldData id="x" />
            """);

        Assert.That(PlayedClientMaps.Missing(table).OrderBy(id => id), Is.EqualTo(new[] { 900002, 900003, 900004 }));
    }

    // The client's field skillUseDisable list: from the available environment's <property>, empty where it lists none,
    // and no entry for a row with no available environment.
    [Test]
    public void SkillUseDisable_IsTheAvailableEnvironmentsList() {
        XmlDocument table = Table("""
            <fieldData id="51000001"><environment><property skillUseDisable="1,2,3,5" /></environment></fieldData>
            <fieldData id="900002"><environment><property /></environment></fieldData>
            <fieldData id="900003"><environment feature="Off"><property skillUseDisable="1" /></environment></fieldData>
            <fieldData id="900004"><environment><property skillUseDisable="4" /></environment><environment feature="Off"><property skillUseDisable="1" /></environment></fieldData>
            <fieldData id="900005" />
            """);
        Dictionary<int, int[]> lists = PlayedClientMaps.SkillUseDisable(table, environment => environment.GetAttribute("feature") != "Off", Select);

        Assert.That(lists[51000001], Is.EqualTo(new[] { 1, 2, 3, 5 }));
        Assert.That(lists[900002], Is.Empty);
        Assert.That(lists.ContainsKey(900003), Is.False, "no available environment");
        Assert.That(lists[900004], Is.EqualTo(new[] { 4 }), "the one that is off is skipped");
        Assert.That(lists.ContainsKey(900005), Is.False, "no environment");
    }

    // The client's useEPSkill: KR 61000003 (MassiveOxQuiz) sets 0 in its <ui>; 02000001 sets 1; a <ui> without the
    // attribute is 1 (fielddata.h:118); a row with no available environment has no entry. The data pack's map xml
    // has 0 for 00000001, which the client allows.
    [Test]
    public void UseEpSkill_IsTheAvailableEnvironmentsUiFlag() {
        XmlDocument table = Table("""
            <fieldData id="61000003"><environment><ui useEPSkill="0" /></environment></fieldData>
            <fieldData id="2000001"><environment><ui useEPSkill="1" /></environment></fieldData>
            <fieldData id="1"><environment><ui /></environment></fieldData>
            <fieldData id="900003"><environment feature="Off"><ui useEPSkill="0" /></environment></fieldData>
            <fieldData id="900004"><environment><ui useEPSkill="0" /></environment><environment feature="Off"><ui useEPSkill="1" /></environment></fieldData>
            """);
        Dictionary<int, bool> flags = PlayedClientMaps.UseEpSkill(table, environment => environment.GetAttribute("feature") != "Off", Select);

        Assert.That(flags[61000003], Is.False);
        Assert.That(flags[2000001], Is.True);
        Assert.That(flags[1], Is.True, "no attribute");
        Assert.That(flags.ContainsKey(900003), Is.False, "no available environment");
        Assert.That(flags[900004], Is.False, "the one that is off is skipped");
    }

    // The ride flag reads like the EP flag: the available environment's <ui useRidee>, 1 when absent (fielddata.cpp:549).
    // The data pack's map xml has 0 for 02000064, whose client row has no attribute.
    [Test]
    public void UseRidee_IsTheAvailableEnvironmentsUiFlag() {
        XmlDocument table = Table("""
            <fieldData id="2000064"><environment><ui /></environment></fieldData>
            <fieldData id="2000065"><environment><ui useRidee="0" useEPSkill="1" /></environment></fieldData>
            <fieldData id="2000066"><environment><ui useRidee="1" useEPSkill="0" /></environment></fieldData>
            <fieldData id="900003"><environment feature="Off"><ui useRidee="0" /></environment></fieldData>
            <fieldData id="900004"><environment><ui useRidee="0" /></environment><environment feature="Off"><ui useRidee="1" /></environment></fieldData>
            <fieldData id="900005"><environment><ui useRidee="x" /></environment></fieldData>
            """);
        Dictionary<int, bool> flags = PlayedClientMaps.UseRidee(table, environment => environment.GetAttribute("feature") != "Off", Select);
        Dictionary<int, bool> ep = PlayedClientMaps.UseEpSkill(table, environment => environment.GetAttribute("feature") != "Off", Select);

        Assert.That(flags[2000064], Is.True, "no attribute");
        Assert.That(flags[2000065], Is.False);
        Assert.That(flags[2000066], Is.True);
        Assert.That(flags.ContainsKey(900003), Is.False, "no available environment");
        Assert.That(flags[900004], Is.False, "the one that is off is skipped");
        Assert.That(flags[900005], Is.True, "no number keeps the default");
        Assert.That(ep[2000065], Is.True, "the two flags are read apart");
        Assert.That(ep[2000066], Is.False);
    }

    [Test]
    public void Missing_TableWithoutRows_IsEmpty() {
        Assert.That(PlayedClientMaps.Missing(Table("")), Is.Empty);
        Assert.That(PlayedClientMaps.Missing(Table("<v key=\"a\" />")), Is.Empty);
    }

    // A map with an empty row or with no row at all is lacking; a table without rows marks nothing.
    [Test]
    public void Lacks_EmptyRowOrNoRow() {
        XmlDocument table = Table("""
            <fieldData id="900001"><environment><xblock name="900001_AA" /></environment></fieldData>
            <fieldData id="900002" />
            """);
        HashSet<int> rows = PlayedClientMaps.Rows(table);
        HashSet<int> missing = PlayedClientMaps.Missing(table);

        Assert.That(rows.OrderBy(id => id), Is.EqualTo(new[] { 900001, 900002 }));
        Assert.That(PlayedClientMaps.Lacks(rows, missing, 900001), Is.False);
        Assert.That(PlayedClientMaps.Lacks(rows, missing, 900002), Is.True, "empty row");
        Assert.That(PlayedClientMaps.Lacks(rows, missing, 900003), Is.True, "no row");
        Assert.That(PlayedClientMaps.Lacks([], [], 900003), Is.False, "no table");
    }

    // The mark is kept in the property JSON: absent in rows ingested before (reads false), kept when set.
    [Test]
    public void Mark_IsFalseWhenAbsentFromTheJson() {
        var property = new MapMetadataProperty(default, default, 0, default, false, 0, 0, 0, 0, default, 0, false, false, false,
            false, false, false, false, false, false, false, 0);
        Assert.That(property.NotInPlayedClient, Is.False);

        string json = JsonSerializer.Serialize(property);
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        node.Remove("NotInPlayedClient");
        Assert.That(JsonSerializer.Deserialize<MapMetadataProperty>(node.ToJsonString())!.NotInPlayedClient, Is.False);

        string marked = JsonSerializer.Serialize(property with { NotInPlayedClient = true });
        Assert.That(JsonSerializer.Deserialize<MapMetadataProperty>(marked)!.NotInPlayedClient, Is.True);
    }

    // The camera horizontal angle: <camera hangle="..."> of the selected environment, 45 when absent or non-numeric
    // (CFieldData::CFieldData and vfunc_1, commonfiles/fielddata.cpp:558, 733).
    [Test]
    public void CameraHAngle_IsTheAvailableEnvironmentsAngle_Or45WhenAbsent() {
        XmlDocument table = Table("""
            <fieldData id="52000033"><environment><camera hangle="0" vangle="45" /></environment></fieldData>
            <fieldData id="2000023"><environment><xblock name="02000023_TW_Ellinia" /></environment></fieldData>
            <fieldData id="2000177"><environment><camera distance="1500" hangle="90" vangle="0" /></environment></fieldData>
            <fieldData id="2000537"><environment><camera hangle="-90" /></environment></fieldData>
            <fieldData id="900001"><environment><camera vangle="45" /></environment></fieldData>
            <fieldData id="900002"><environment><camera hangle="x" /></environment></fieldData>
            <fieldData id="900003"><environment feature="Off"><camera hangle="0" /></environment></fieldData>
            <fieldData id="900004"><environment feature="Live"><camera hangle="0" /></environment><environment feature="Test"><camera hangle="90" /></environment></fieldData>
            """);
        Dictionary<int, float> angles = PlayedClientMaps.CameraHAngle(table, environment => environment.GetAttribute("feature") != "Off", Select);

        Assert.That(angles[52000033], Is.EqualTo(0f));
        Assert.That(angles[2000023], Is.EqualTo(45f), "no camera element");
        Assert.That(angles[2000177], Is.EqualTo(90f));
        Assert.That(angles[2000537], Is.EqualTo(-90f));
        Assert.That(angles[900001], Is.EqualTo(45f), "no hangle attribute");
        Assert.That(angles[900002], Is.EqualTo(45f), "non-numeric keeps default");
        Assert.That(angles.ContainsKey(900003), Is.False, "no available environment");
        Assert.That(angles[900004], Is.EqualTo(0f), "higher feature level wins");
    }

    // Stored JSON (PropertyBuilderExtensions.Options) keeps an explicit CameraHAngle of 0 and reads a pre-ingest row
    // without the property as 45.
    [Test]
    public void CameraHAngle_JsonRoundTripsZero_AndDefaultsAbsentTo45() {
        var property = new MapMetadataProperty(default, default, 0, default, false, 0, 0, 0, 0, default, 0, false, false, false,
            false, false, false, false, false, false, false, 0);
        Assert.That(property.CameraHAngle, Is.EqualTo(45f));

        var options = (JsonSerializerOptions) typeof(Maple2.Database.Extensions.StoredJson).Assembly
            .GetType("Maple2.Database.Extensions.PropertyBuilderExtensions")!
            .GetField("Options", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(null)!;

        string zeroJson = JsonSerializer.Serialize(property with { CameraHAngle = 0f }, options);
        Assert.That(JsonSerializer.Deserialize<MapMetadataProperty>(zeroJson, options)!.CameraHAngle, Is.EqualTo(0f));

        var node = System.Text.Json.Nodes.JsonNode.Parse(zeroJson)!.AsObject();
        node.Remove("CameraHAngle");
        Assert.That(JsonSerializer.Deserialize<MapMetadataProperty>(node.ToJsonString(), options)!.CameraHAngle, Is.EqualTo(45f));
    }
}
