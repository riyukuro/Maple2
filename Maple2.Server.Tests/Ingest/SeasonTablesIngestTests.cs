using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The season ids the server names come from the played client's season tables (CSeasonDataTable::Load reads its own
// Table/SeasonData_<type>.xml for DarkStream, PvP, GuildPvP, UgcmapCommendation, Arcade, WorldChampion and
// BossColosseum): the client keys its arcade ranking (uiarcademaindialog.cpp), the ranking dialog's season tabs
// (uigamerankingdialog.cpp) and its guild championship (CGuildInfo::UpdateSeason) by its own current season id, and
// the data pack's table is extended to years the played client's is not.
public class SeasonTablesIngestTests {
    private const string Names = "arcade bosscolosseum darkstream guildpvp maplesurvival maplesurvival_squad pvp ugcmapcommendation worldchampion";

    private static string Season(int id, string start, string end) =>
        $"<Season seasonID=\"{id}\" seasonName=\"s{id}\" eventStart=\"{start}\" eventEnd=\"{end}\" grade1=\"1\" grade2=\"2\" grade3=\"3\" grade4=\"4\" grade5=\"5\" grade6=\"6\" grade7=\"7\" />";

    private static string Table(params string[] rows) => "<ms2>" + string.Concat(rows) + "</ms2>";

    // One pack from files (path -> xml), written under root and packed as the other ingest tests do.
    private static string Pack(string root, string name, params (string Path, string Xml)[] files) {
        string dir = Path.Combine(root, name);
        foreach ((string path, string xml) in files) {
            string file = Path.Combine(dir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            System.IO.File.WriteAllText(file, xml);
        }
        string m2d = Path.Combine(root, $"{name}.m2d");
        PlayedClientOverlay.Create(PlayedClientOverlay.Files([dir]), m2d);
        return m2d;
    }

    // The data pack lists every season type with the extended row (season 900, today); the played client's own tables
    // are given per type.
    private static SeasonDataTable Ingest(params (string Type, string Xml)[] played) => Ingest("KR", true, played);

    private static SeasonDataTable Ingest(string locale, bool withPlayedPack, params (string Type, string Xml)[] played) {
        string folder = locale.ToLowerInvariant();
        string oldLocale = FeatureLocaleFilter.Locale;
        string root = Directory.CreateTempSubdirectory("ms2-season-test-").FullName;
        try {
            FeatureLocaleFilter.Locale = locale;
            string now = Season(900, "2026-12-04-00-00-00", "2026-12-11-00-00-00");
            string dataTable = Table(Season(1, "2016-03-25-00-00-00", "2016-04-01-00-00-00"), now);
            string data = Pack(root, "data", Names.Split(' ').Select(type => ($"table/{folder}/seasondata_{type}.xml", dataTable)).ToArray());
            string playedPack = Pack(root, "played", played.Select(table => ($"table/{folder}/seasondata_{table.Type}.xml", table.Xml)).Append(($"table/{folder}/other.xml", "<ms2 />")).ToArray());
            using var dataReader = new M2dReader(data);
            using var playedReader = withPlayedPack ? new M2dReader(playedPack) : null;
            PackTables.Load(dataReader, locale);
            var mapper = new TableMapper(dataReader, "en", playedReader, null, locale);
            MethodInfo parse = typeof(TableMapper).GetMethod("ParseSeasonDataTable", BindingFlags.NonPublic | BindingFlags.Instance)!;
            return (SeasonDataTable) parse.Invoke(mapper, null)!;
        } finally {
            FeatureLocaleFilter.Locale = oldLocale;
            Directory.Delete(root, true);
        }
    }

    // The arcade, Colosseum and guild championship tables are the played client's: a pack season the client does not
    // list (900) is not in them. The client has no current arcade season today; the server's seasons roll on weekly from the last row.
    [Test, NonParallelizable]
    public void Arcade_Boss_GuildPvp_TakeThePlayedClientsRows() {
        SeasonDataTable table = Ingest(
            ("arcade", Table(Season(1, "2016-03-25-00-00-00", "2016-04-01-00-00-00"))),
            ("bosscolosseum", Table(Season(202649, "2026-12-04-00-00-00", "2026-12-11-00-00-00"))),
            ("guildpvp", Table(Season(7, "2017-04-20-19-00-00", "2017-05-30-22-00-00"))));
        Assert.Multiple(() => {
            Assert.That(table.Arcade.Keys, Is.EqualTo(new[] { 1 }));
            Assert.That(table.Boss.Keys, Is.EqualTo(new[] { 202649 }));
            Assert.That(table.GuildPvp.Keys, Is.EqualTo(new[] { 7 }));
            Assert.That(table.Boss[202649].Grades, Is.EqualTo(new[] { 1, 2, 3, 4, 5, 6, 7 }));
            Assert.That(table.Boss[202649].StartTime, Is.EqualTo(new DateTime(2026, 12, 4)));
            Assert.That(ArcadeSeasonNow(table), Is.EqualTo(1 + 1 + (int) ((new DateTime(2026, 12, 9, 15, 0, 0) - new DateTime(2016, 4, 1)).TotalDays / 7)));
        });
    }

    private static int ArcadeSeasonNow(SeasonDataTable table) =>
        Maple2.Model.Game.Dungeon.ArcadeBest.SeasonAt(table.Arcade, new DateTime(2026, 12, 9, 15, 0, 0));

    // A type the played client has no file for keeps the data pack's rows, and so do the types the client has no season
    // table of (Survival and its squad) or no server reader of.
    [Test, NonParallelizable]
    public void WithoutAPlayedFile_TheDataPackRowsStay() {
        SeasonDataTable table = Ingest(("pvp", Table(Season(81, "2022-12-15-07-00-00", "2023-01-12-07-00-00"))));
        Assert.Multiple(() => {
            Assert.That(table.Pvp.Keys, Is.EqualTo(new[] { 81 }));
            Assert.That(table.Arcade.Keys, Is.EquivalentTo(new[] { 1, 900 }));
            Assert.That(table.Boss.Keys, Is.EquivalentTo(new[] { 1, 900 }));
            Assert.That(table.GuildPvp.Keys, Is.EquivalentTo(new[] { 1, 900 }));
            Assert.That(table.Survival.Keys, Is.EquivalentTo(new[] { 1, 900 }));
            Assert.That(table.SurvivalSquad.Keys, Is.EquivalentTo(new[] { 1, 900 }));
        });
    }

    // A played client's survival file would not be read: the client has no such table.
    [Test, NonParallelizable]
    public void Survival_IsNotTakenFromThePlayedClient() {
        SeasonDataTable table = Ingest(("maplesurvival", Table(Season(5, "2020-01-01-00-00-00", "2020-02-01-00-00-00"))));
        Assert.That(table.Survival.Keys, Is.EquivalentTo(new[] { 1, 900 }));
    }

    // The GMS2 profile (LOCALE=NA): with no played client pack the data pack's NA table is read as before, and a played
    // client's table/na file is its season table, as table/kr is for the KR profile.
    [Test, NonParallelizable]
    public void NaLocale_KeepsThePackTablesWithoutAPlayedPack_AndReadsThePlayedNaFolder() {
        SeasonDataTable pack = Ingest("NA", false);
        SeasonDataTable played = Ingest("NA", true, ("arcade", Table(Season(3, "2023-01-01-00-00-00", "2023-02-01-00-00-00"))));
        Assert.Multiple(() => {
            Assert.That(pack.Arcade.Keys, Is.EquivalentTo(new[] { 1, 900 }));
            Assert.That(pack.GuildPvp.Keys, Is.EquivalentTo(new[] { 1, 900 }));
            Assert.That(played.Arcade.Keys, Is.EqualTo(new[] { 3 }));
            Assert.That(played.Boss.Keys, Is.EquivalentTo(new[] { 1, 900 }));
        });
    }
}
