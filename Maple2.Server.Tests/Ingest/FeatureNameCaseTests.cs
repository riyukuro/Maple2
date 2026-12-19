using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.Parser.Tools;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The client looks a feature name up without case (CFeatureManager m_nameLevels, CStringElementTraitsI;
// commonfiles/featuremanager.h:112), and some rows write a table name in another case: "event" (quests 30000422 and
// 60110247 to 60110249 of the played client's quest table, drop box 340000671) and "season3" (30 spawn regions of
// table/mapspawntag.xml on 02000235 and 02000236). Before, the ingest's filter compared names exactly and left those
// rows out while the table's Event and Season3 are on.
[NonParallelizable]
public class FeatureNameCaseTests {
    private static XmlDocument Document(string xml) {
        var document = new XmlDocument();
        document.LoadXml(xml);
        return document;
    }

    [Test]
    public void ClientEnabled_FromTheParsersFilter_LooksNamesUpWithoutCase() {
        Dictionary<string, int> client = FeatureLevels.ClientEnabled(new Dictionary<string, int> { ["Event"] = 1, ["Season3"] = 3, ["NoLevel"] = 0 });
        Assert.Multiple(() => {
            Assert.That(client.TryGetValue("event", out int level) ? level : -1, Is.EqualTo(1));
            Assert.That(client.ContainsKey("SEASON3"), Is.True);
            Assert.That(client.ContainsKey("nolevel"), Is.False);
        });
    }

    [Test]
    public void ClientEnabled_FromTheTables_LooksNamesUpWithoutCase() {
        XmlDocument setting = Document("""<ms2><setting type="Live" KR="30" /></ms2>""");
        XmlDocument feature = Document("""<ms2><feature name="Event" KR="1" /><feature name="Later" KR="31" /></ms2>""");
        Dictionary<string, int> client = FeatureLevels.ClientEnabled(setting, feature, "KR", "Live", out int _);
        Assert.Multiple(() => {
            Assert.That(client.ContainsKey("event"), Is.True);
            Assert.That(client.ContainsKey("later"), Is.False);
        });
    }

    // The server's runtime lookup (FeatureTable.IsOn) folds case as the client's map does, also after the table went
    // through the stored json, whose dictionary compares exactly. Before, IsOn("event") was off with Event on.
    [Test]
    public void FeatureTable_IsOn_LooksNamesUpWithoutCase() {
        var table = new FeatureTable(new Dictionary<string, int> { ["Event"] = 1, ["Season3"] = 3 });
        FeatureTable stored = System.Text.Json.JsonSerializer.Deserialize<FeatureTable>(System.Text.Json.JsonSerializer.Serialize(table))!;
        Assert.Multiple(() => {
            foreach (FeatureTable features in new[] { table, stored }) {
                Assert.That(features.IsOn("Event"), Is.True);
                Assert.That(features.IsOn("event"), Is.True);
                Assert.That(features.IsOn("SEASON3"), Is.True);
                Assert.That(features.IsOn("Season4"), Is.False);
            }
        });
    }

    // A miss looks in a copy keyed without case, built once per Enabled dictionary and kept outside the record: a
    // lookup changes neither the table's equality nor its json, and a `with` copy answers from its own Enabled.
    [Test]
    public void FeatureTable_IsOn_TheFoldedCopy_LeavesTheRecordAsItWas() {
        var enabled = new Dictionary<string, int>(StringComparer.Ordinal) { ["Event"] = 1, ["Season3"] = 3 };
        var table = new FeatureTable(enabled);
        var same = new FeatureTable(enabled);
        string json = System.Text.Json.JsonSerializer.Serialize(table);
        Assert.Multiple(() => {
            for (int i = 0; i < 3; i++) {
                Assert.That(table.IsOn("event"), Is.True);
                Assert.That(table.IsOn("season3"), Is.True);
                Assert.That(table.IsOn("Season4"), Is.False);
            }
            Assert.That(table, Is.EqualTo(same));
            Assert.That(table.GetHashCode(), Is.EqualTo(same.GetHashCode()));
            Assert.That(System.Text.Json.JsonSerializer.Serialize(table), Is.EqualTo(json));

            FeatureTable other = table with { Enabled = new Dictionary<string, int> { ["Other"] = 2 } };
            Assert.That(other.IsOn("other"), Is.True);
            Assert.That(other.IsOn("event"), Is.False);
            Assert.That(table.IsOn("other"), Is.False);

            var keyedWithoutCase = new FeatureTable(new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["Event"] = 1 });
            Assert.That(keyedWithoutCase.IsOn("EVENT"), Is.True);
            Assert.That(keyedWithoutCase.IsOn("Season3"), Is.False);
        });
    }

    // The parser's filter takes a row by Features.ContainsKey, so the comparer carries over to every table it filters.
    [Test]
    public void TheParsersFilter_KeepsARowNamingAnOnFeatureInAnotherCase() {
        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            FeatureLocaleFilter.Features = FeatureLevels.ClientEnabled(new Dictionary<string, int> { ["Event"] = 1 });
            Assert.Multiple(() => {
                Assert.That(FeatureLocaleFilter.FeatureEnabled("event"), Is.True);
                Assert.That(FeatureLocaleFilter.FeatureEnabled("Event"), Is.True);
                Assert.That(FeatureLocaleFilter.FeatureEnabled("Season3"), Is.False);
            });
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }

    private static readonly Regex FeatureAttribute = new("feature=\"([^\"]+)\"", RegexOptions.Compiled);
    private static readonly Regex FeatureName = new("<feature name=\"([^\"]*)\"", RegexOptions.Compiled);

    // Every feature attribute of the data pack (Xml.m2d and Server.m2d) and of the played client's pack that names a
    // table feature in another case is decided as the table's name is. Lists the names and counts.
    // Needs MS2_DATA_FOLDER (with Xml.m2d and Server.m2d); MS2_PLAYED_CLIENT_XML and LOCALE as the ingest takes them.
    [Test]
    public void EveryFeatureAttribute_IsDecidedAsItsTableNameIs() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d")) || !System.IO.File.Exists(Path.Combine(root, "Server.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d and Server.m2d");
        }
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            using var xml = new M2dReader(Path.Combine(root!, "Xml.m2d"));
            using var server = new M2dReader(Path.Combine(root!, "Server.m2d"));
            using M2dReader? played = string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath) ? null : new M2dReader(playedPath);
            // The filter the ingest sets (Program.cs): the pack's feature table, then the played client's when there is one.
            Filter.Load(xml, locale, env);
            FeatureLevels.Apply();
            M2dReader tables = xml;
            if (played != null && FeatureLevels.PlayedEnabled(played, locale, env, out int _) is { } enabled) {
                FeatureLocaleFilter.Features = enabled;
                tables = played;
            }
            PackFileEntry featureTable = tables.Files.First(file => string.Equals(file.Name, FeatureLevels.FeatureTable, StringComparison.OrdinalIgnoreCase));
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match match in FeatureName.Matches(tables.GetString(featureTable))) {
                names.TryAdd(match.Groups[1].Value, match.Groups[1].Value);
            }

            int attributes = 0;
            var otherCase = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var wrong = new SortedSet<string>(StringComparer.Ordinal);
            foreach ((string pack, M2dReader reader) in new[] { ("Xml", xml), ("Server", server), ("played", played) }.Where(entry => entry.Item2 != null).Select(entry => (entry.Item1, entry.Item2!))) {
                foreach (PackFileEntry file in reader.Files.Where(file => file.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))) {
                    foreach (Match match in FeatureAttribute.Matches(reader.GetString(file))) {
                        attributes++;
                        string value = match.Groups[1].Value;
                        if (!names.TryGetValue(value, out string? name) || name == value) {
                            continue;
                        }
                        otherCase[$"{pack} {value} ({name})"] = otherCase.GetValueOrDefault($"{pack} {value} ({name})") + 1;
                        if (FeatureLocaleFilter.FeatureEnabled(value) != FeatureLocaleFilter.FeatureEnabled(name)) {
                            wrong.Add($"{pack} {file.Name}: {value} is {(FeatureLocaleFilter.FeatureEnabled(value) ? "on" : "off")}, {name} is not");
                        }
                    }
                }
            }
            TestContext.Out.WriteLine($"{locale}: {attributes} feature attributes, {otherCase.Values.Sum()} name a table feature in another case:");
            foreach ((string key, int count) in otherCase) {
                TestContext.Out.WriteLine($"  {key}: {count}, {(FeatureLocaleFilter.FeatureEnabled(key.Split(' ')[1]) ? "on" : "off")}");
            }
            Assert.That(wrong, Is.Empty);
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }

    // KR with the played client: its four "event" quests are ingested, and its "season3" spawn regions are read
    // (02000235 point 20 has no BattleField61to65 row; points 1 to 19 keep the BattleField61to65 rows, level 26
    // over Season3's 3, as the parser picks between the rows of a point by level).
    [Test]
    public void KrPlayed_TheEventQuests_AndTheSeason3Regions() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))
                || string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath)) {
            Assert.Ignore("MS2_DATA_FOLDER and MS2_PLAYED_CLIENT_XML are not set to a data pack and a played client pack");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        if (locale != "KR") {
            Assert.Ignore("the rows are KR's");
        }
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
            using var played = new M2dReader(playedPath!);
            Filter.Load(reader, locale, env);
            FeatureLevels.Apply();
            Dictionary<string, int>? playedFeatures = FeatureLevels.PlayedEnabled(played, locale, env, out int level);
            Assert.That(playedFeatures != null && level > 0, Is.True, $"the played client has no {env} level for {locale}");
            FeatureLocaleFilter.Features = playedFeatures!;
            PackTables.Load(reader, locale);

            IReadOnlyList<QuestMetadata> quests = MappedRows.Get("en", Path.Combine(root!, "Xml.m2d"), playedPath,
                language => new QuestMapper(reader, language, played));
            HashSet<int> ids = quests.Select(quest => quest.Id).ToHashSet();
            Assert.That(new[] { 30000422, 60110247, 60110248, 60110249 }.Where(id => !ids.Contains(id)), Is.Empty, "event quests left out");

            var regions = new Dictionary<int, List<(int Point, int Max)>>();
            foreach ((int mapId, IEnumerable<Maple2.File.Parser.Xml.Table.MapSpawnTag.Region> rows) in PackTables.NewParser(played, "en").ParseMapSpawnTag()) {
                if (mapId is 2000235 or 2000236) {
                    regions[mapId] = rows.Select(row => (row.spawnPointID, row.difficulty)).ToList();
                }
            }
            Assert.Multiple(() => {
                Assert.That(regions[2000235], Does.Contain((20, 50)), "the season3 region without a later row");
                Assert.That(regions[2000235].Where(row => row.Point is >= 1 and <= 19).Select(row => row.Max).Distinct(), Is.EquivalentTo(new[] { 62 }));
                Assert.That(regions[2000236].Where(row => row.Point is >= 1 and <= 10).Select(row => row.Max).Distinct(), Is.EquivalentTo(new[] { 63 }));
                Assert.That(regions.Values.All(list => list.Select(row => row.Point).Distinct().Count() == list.Count), Is.True, "one region per point");
            });
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }
}
