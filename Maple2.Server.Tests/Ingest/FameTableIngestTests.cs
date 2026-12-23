using System;
using System.IO;
using System.Linq;
using System.Reflection;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The alliance (fame) tables are the played client's when LOCALE is not the data pack's region: the NA pack has no row
// of the Georg alliance (9), whose season, officer, grades and mission picks the KR client has (feature Fame_Geo01).
[NonParallelizable]
public class FameTableIngestTests {
    private const AllianceType Georg = (AllianceType) 9;
    private const int GeorgOfficer = 108;

    private const string Def = """<ms2><season name="SkyFotress" requireQuest="91000013"><fame alliance="DarkWind" officerNpcKind="100" /></season></ms2>""";
    private const string Pick = """<ms2><environment locale=""><method type="FixedCountPerAlliance" repeatType="2" pickCountByRank="1"><alliance id="DarkWind" /></method></environment></ms2>""";
    private const string Fame = """<ms2><fame alliance="DarkWind" grade="1" requirePoint="0" /></ms2>""";
    private const string Log = """<ms2><fame id="1" alliance="DarkWind" grade="1" /></ms2>""";

    private static readonly string PlayedDef = Def.Replace("</ms2>", """<season name="Georg" requireQuest="91001010"><fame alliance="Georg" officerNpcKind="108" /></season></ms2>""");
    private static readonly string PlayedPick = Pick.Replace("</environment>", """<method type="FixedCountPerAlliance" repeatType="2" pickCountByRank="1,1,1,0,0" reloadOnComplete="91001010"><alliance id="Georg" /></method></environment>""");
    private static readonly string PlayedFame = Fame.Replace("</ms2>", """<fame alliance="Georg" grade="1" requirePoint="0" /><fame alliance="Georg" grade="2" requirePoint="34000" /></ms2>""");

    private static string Pack(string root, string name, string def, string pick, string fame) {
        string dir = Path.Combine(root, name);
        Directory.CreateDirectory(Path.Combine(dir, "table", "na"));
        System.IO.File.WriteAllText(Path.Combine(dir, "table", "na", "other.xml"), "<ms2 />"); // the pack's region folder
        foreach ((string file, string xml) in new[] { ("famedef", def), ("famepickmethod", pick), ("fame", fame), ("famelog", Log) }) {
            System.IO.File.WriteAllText(Path.Combine(dir, "table", $"{file}.xml"), xml);
        }
        string m2d = Path.Combine(root, $"{name}.m2d");
        PlayedClientOverlay.Create(PlayedClientOverlay.Files([dir]), m2d);
        return m2d;
    }

    private static FameTable Parse(M2dReader data, M2dReader? played, string locale) {
        var mapper = new TableMapper(data, "en", played, null, locale);
        return (FameTable) typeof(TableMapper).GetMethod("ParseFame", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(mapper, null)!;
    }

    // Under the pack's own region the pack's rows stay, whatever the played client has.
    [TestCase("KR", true)]
    [TestCase("NA", false)]
    public void Georg_ComesFromThePlayedClient(string locale, bool georg) {
        string oldLocale = FeatureLocaleFilter.Locale;
        string root = Directory.CreateTempSubdirectory("ms2-fame-test-").FullName;
        try {
            FeatureLocaleFilter.Locale = locale;
            using var data = new M2dReader(Pack(root, "data", Def, Pick, Fame));
            using var played = new M2dReader(Pack(root, "played", PlayedDef, PlayedPick, PlayedFame));
            PackTables.Load(data, "NA");
            FameTable table = Parse(data, played, locale);
            Assert.Multiple(() => {
                Assert.That(table.PickMethods.SelectMany(method => method.Alliances).Any(alliance => alliance.Type == Georg), Is.EqualTo(georg));
                Assert.That(table.OfficerNpcKinds.ContainsKey(GeorgOfficer), Is.EqualTo(georg));
                Assert.That(table.SeasonRequireQuest(3), Is.EqualTo(georg ? 91001010 : 0));
                Assert.That(table.Grades.Where(grade => grade.Alliance == Georg).Select(grade => grade.RequirePoint), Is.EqualTo(georg ? new[] { 0, 34000 } : Array.Empty<int>()));
                Assert.That(table.Grades.Count(grade => grade.Alliance == AllianceType.DarkWind), Is.EqualTo(1));
            });
        } finally {
            FeatureLocaleFilter.Locale = oldLocale;
            Directory.Delete(root, true);
        }
    }

    // The whole tables, with and without the played client: every row of the other alliances stays as the data pack has
    // it, and Georg's rows come on KR only.
    [Test]
    public void OverTheData_OnlyGeorgIsAdded() {
        string xml = Path.Combine(Environment.GetEnvironmentVariable("MS2_DATA_FOLDER") ?? "", "Xml.m2d");
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (!System.IO.File.Exists(xml)) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string error), Is.True, error);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
        using var data = new M2dReader(xml);
        using M2dReader? played = System.IO.File.Exists(playedPath) ? new M2dReader(playedPath) : null;
        Maple2.File.Parser.Tools.Filter.Load(data, locale, env);
        FeatureLevels.Apply();
        PackTables.Load(data, locale);

        FameTable pack = Parse(data, null, locale);
        FameTable now = Parse(data, played, locale);
        string[] before = Rows(pack);
        string[] after = Rows(now);
        string[] added = after.Except(before).ToArray();
        TestContext.Out.WriteLine($"{locale}: {before.Length} rows from the pack, {after.Length} now, {added.Length} added, {before.Except(after).Count()} gone");
        Assert.Multiple(() => {
            Assert.That(before, Is.Not.Empty);
            Assert.That(before.Except(after), Is.Empty);
            Assert.That(added.Where(row => !row.Contains("91001010") && !row.StartsWith($"{(int) Georg} ")), Is.Empty);
            Assert.That(added.Length > 0, Is.EqualTo(played != null && locale == "KR"), string.Join("; ", added));
        });
    }

    // Every stored row as text, its alliance's number first.
    private static string[] Rows(FameTable table) => table.PickMethods
        .SelectMany(method => method.Alliances.Select(alliance => $"{(int) alliance.Type} pick {method.Combination} {method.Repeat} {string.Join(',', method.PickCountByRank)} {method.ReloadOnAccept} {method.ReloadOnComplete} {alliance.MaxCount}"))
        .Concat(table.OfficerNpcKinds.Select(officer => $"{(int) officer.Value} officer {officer.Key}"))
        .Concat(table.Grades.Select(grade => $"{(int) grade.Alliance} grade {grade.Level} {grade.RequirePoint}"))
        .Concat(table.Logs.Select(log => $"{log}"))
        .Concat(Enumerable.Range(1, 3).Where(season => table.SeasonRequireQuest(season) != 0).Select(season => $"season {season} {table.SeasonRequireQuest(season)}"))
        .ToArray();
}
