using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// Client tables that a pack has only in the folder of its region (table/kr/, table/na/): asked for as table/<name>
// they were not found and nothing said so. maidsalary.xml is there in both packs, so every maid's salary was 0; the NA
// client has dungeonroom.xml, dungeonrewardcoupon.xml, itemextraction.xml and setiteminfo.xml there too, which
// counts when it is the played client.
[NonParallelizable]
public class RegionFolderTablesDataTests {
    private string oldLocale = null!;
    private Dictionary<string, int> oldFeatures = null!;

    [SetUp]
    public void SetUp() {
        oldLocale = FeatureLocaleFilter.Locale;
        oldFeatures = FeatureLocaleFilter.Features;
    }

    [TearDown]
    public void TearDown() {
        FeatureLocaleFilter.Locale = oldLocale;
        FeatureLocaleFilter.Features = oldFeatures;
    }

    // Every maid of the data has the salary of its row, as the client's price table reads it (CPriceTable::LoadSalary).
    [Test]
    public void EveryMaidHasTheSalaryOfItsRow() {
        using var packs = new Packs();
        MaidTable table = Parse<MaidTable>(packs.Mapper(packs.Played), "ParseMaidTable");

        XmlDocument document = Document(packs.Played, packs.Locale, "maidsalary.xml") ?? Document(packs.Data, PackTables.Locale, "maidsalary.xml")!;
        Dictionary<int, (int, int)> rows = document.SelectNodes("ms2/key")!.OfType<XmlElement>()
            .ToDictionary(row => int.Parse(row.GetAttribute("id")), row => (int.Parse(row.GetAttribute("SalaryType")), int.Parse(row.GetAttribute("SalaryAmount"))));
        Assert.Multiple(() => {
            Assert.That(table.Entries, Has.Count.EqualTo(30));
            foreach (MaidTable.Entry maid in table.Entries.Values) {
                Assert.That((maid.SalaryType, maid.Salary), Is.EqualTo(rows.GetValueOrDefault(maid.MaidId)), $"maid {maid.MaidId}");
            }
            Assert.That(table.Entries.Values.Count(maid => maid.SalaryType == 0 && maid.Salary == 69000), Is.EqualTo(8), "paid in mesos");
            Assert.That(table.Entries.Values.Count(maid => maid is { SalaryType: 1, Salary: 190 or 290 or 490 }), Is.EqualTo(22), "paid in merets");
        });
    }

    // The rooms and coupons of a played client that has them in its region's folder.
    [Test]
    public void ThePlayedClientsRoomsAreReadFromItsRegionsFolder() {
        using var packs = new Packs();
        // A room that is entered without a limit and without a ticket when no played client is given.
        int roomId = Parse<DungeonRoomTable>(packs.Mapper(null), "ParseDungeonRoom").Entries.Values.First(room => !room.LimitEnter && room.ExtraRewardTicket == null).Id;
        string folder = $"table/{packs.Locale.ToLowerInvariant()}";

        using var client = new TempPack(
            ($"{folder}/dungeonroom.xml", $"<ms2><dungeonRoom dungeonRoomID=\"{roomId}\" limitEnter=\"1\" rewardCount=\"7\" extraRewardTicketTableID=\"1\" extraRewardTicketBaseCount=\"2\" /></ms2>"),
            ($"{folder}/dungeonrewardcoupon.xml", "<ms2><dungeonRewardCoupon id=\"1\" baseItemID=\"30001197\" maxExtraCount=\"4\" ><baseRate v=\"1\" /><baseRate v=\"3\" /></dungeonRewardCoupon></ms2>"));
        DungeonRoomMetadata room = Parse<DungeonRoomTable>(packs.Mapper(client.Reader), "ParseDungeonRoom").Entries[roomId];

        Assert.Multiple(() => {
            Assert.That(room.LimitEnter, Is.True);
            Assert.That(room.Reward.Count, Is.EqualTo(7));
            Assert.That(room.ExtraRewardTicket, Is.Not.Null);
            Assert.That(room.ExtraRewardTicket?.BaseCount, Is.EqualTo(2));
            Assert.That(room.ExtraRewardTicket?.BaseItemId, Is.EqualTo(30001197));
            Assert.That(room.ExtraRewardTicket?.MaxExtraCount, Is.EqualTo(4));
            Assert.That(room.ExtraRewardTicket?.BaseRates, Is.EqualTo(new[] { 1, 3 }));
        });
    }

    // The items the played client's glamour anvil and set tables name, from the region's folder and from table/.
    [TestCase("itemextraction.xml", "key", "TargetItemID", true)]
    [TestCase("itemextraction.xml", "key", "TargetItemID", false)]
    [TestCase("setiteminfo.xml", "set", "itemIDs", true)]
    [TestCase("setiteminfo.xml", "set", "itemIDs", false)]
    public void ThePlayedClientsItemListsAreReadFromItsRegionsFolder(string name, string element, string attribute, bool regional) {
        using var packs = new Packs();
        string folder = regional ? $"table/{packs.Locale.ToLowerInvariant()}" : "table";
        using var client = new TempPack(($"{folder}/{name}", $"<ms2><{element} {attribute}=\"11300001,11300002\" /></ms2>"));

        var mapper = new ItemMapper(packs.Data, "en", false, client.Reader);
        var ids = (HashSet<int>) typeof(ItemMapper).GetMethod("PlayedTableIds", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(mapper, [name, element, attribute, (Func<XmlElement, bool>) (_ => true)])!;

        Assert.That(ids, Is.EquivalentTo(new[] { 11300001, 11300002 }));
    }

    private static XmlDocument? Document(M2dReader? reader, string locale, string name) => ClientListedRows.PlayedTable(reader, locale, name);

    private static T Parse<T>(TableMapper mapper, string method) =>
        (T) typeof(TableMapper).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(mapper, null)!;

    // A client pack of the given files, gone with its folder afterwards.
    private sealed class TempPack : IDisposable {
        private readonly string root = Directory.CreateTempSubdirectory("ms2-region-table-test-").FullName;
        public readonly M2dReader Reader;

        public TempPack(params (string Path, string Xml)[] files) {
            string dir = Path.Combine(root, "files");
            foreach ((string path, string xml) in files) {
                string file = Path.Combine(dir, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                System.IO.File.WriteAllText(file, xml);
            }
            string m2d = Path.Combine(root, "played.m2d");
            PlayedClientOverlay.Create(PlayedClientOverlay.Files([dir]), m2d);
            Reader = new M2dReader(m2d);
        }

        public void Dispose() {
            Reader.Dispose();
            Directory.Delete(root, true);
        }
    }

    // The data packs of the run, with the locale, features and pack region set as Program.cs sets them.
    private sealed class Packs : IDisposable {
        public readonly M2dReader Data;
        public readonly M2dReader? Played;
        public readonly string Locale;

        public Packs() {
            string xml = Path.Combine(Environment.GetEnvironmentVariable("MS2_DATA_FOLDER") ?? "", "Xml.m2d");
            string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
            if (!System.IO.File.Exists(xml)) {
                Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
            }
            Assert.That(Maple2.Tools.Locale.TryRead(out Locale, out string error), Is.True, error);
            Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
            Data = new M2dReader(xml);
            Played = System.IO.File.Exists(playedPath) ? new M2dReader(playedPath) : null;
            Maple2.File.Parser.Tools.Filter.Load(Data, Locale, env);
            FeatureLevels.Apply();
            PackTables.Load(Data, Locale);
        }

        public TableMapper Mapper(M2dReader? played) => new(Data, "en", played, null, Locale);

        public void Dispose() {
            Data.Dispose();
            Played?.Dispose();
        }
    }
}
