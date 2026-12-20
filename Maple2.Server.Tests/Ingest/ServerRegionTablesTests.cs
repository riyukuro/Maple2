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
using Maple2.File.Parser;
using Maple2.File.Parser.Tools;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// ServerRegionTables: the server pack's region files (table/Server/<region>/) are read from the LOCALE folder first,
// then NA; the OX quiz set is the KMS one on a KR ingest in Korean only.
public class ServerRegionTablesTests {
    private string root = "";

    [SetUp]
    public void SetUp() {
        root = Directory.CreateTempSubdirectory("ms2-server-region-").FullName;
    }

    [TearDown]
    public void TearDown() {
        Directory.Delete(root, true);
    }

    // A server pack of the files, names as written, in this order.
    private M2dReader Pack(params (string Name, string Xml)[] files) {
        var named = new List<PlayedClientOverlay.NamedFile>();
        foreach ((string name, string xml) in files) {
            string path = Path.Combine(root, "src", name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllText(path, xml);
            named.Add(new PlayedClientOverlay.NamedFile(name, path));
        }
        string m2d = Path.Combine(root, $"pack{Directory.GetFiles(root, "*.m2d").Length}.m2d");
        PlayedClientOverlay.CreateInOrder(named, m2d);
        return new M2dReader(m2d);
    }

    private static string Events(int id) => $"<ms2><gameEvent gameEventID=\"{id}\" eventType=\"SAHotTime\" /></ms2>";

    // The NA file comments out a row the KR file has (the 9 special hairs in the KMS pack); Sanitizer.RemoveEmpty drops
    // the empty attribute as the parser's read does.
    private static string Hair(int shopId, bool commented) =>
        $"<ms2><shop shopID=\"{shopId}\" categoryID=\"1\" couponTag=\"\"><itemGroup saleStartTime=\"2020-07-09-08-00-00\">" +
        (commented ? "<!--<item id=\"10200230\" weight=\"5\" />-->" : "<item id=\"10200230\" weight=\"5\" />") +
        "<item id=\"10200229\" weight=\"5\" /></itemGroup></shop></ms2>";

    private static string Quiz(int id, int level) => $"<ms2><OxQuiz quizID=\"{id}\" categoryID=\"1\" categoryStr=\"\" quizStr=\"q\" level=\"{level}\" answer=\"1\" answerStr=\"a\" /></ms2>";

    [Test]
    public void GameEvent_LocaleFolderFirst() {
        using M2dReader reader = Pack(("table/Server/KR/GameEvent.xml", Events(2)), ("table/Server/NA/GameEvent.xml", Events(1)),
            ("table/Server/CN/GameEvent.xml", Events(3)));
        var parser = new ServerTableParser(reader);
        Assert.Multiple(() => {
            Assert.That(ServerRegionTables.GameEvents(reader, parser, "KR").Select(e => e.Id), Is.EqualTo(new[] { 2 }));
            Assert.That(ServerRegionTables.GameEvents(reader, parser, "NA").Select(e => e.Id), Is.EqualTo(new[] { 1 }));
            // only the KR folder is read: another locale reads NA, though the pack has its folder
            Assert.That(ServerRegionTables.GameEvents(reader, parser, "CN").Select(e => e.Id), Is.EqualTo(new[] { 1 }));
            Assert.That(ServerRegionTables.RegionPath(reader, "CN", ServerRegionTables.GameEventFile), Is.EqualTo("table/Server/NA/GameEvent.xml"));
        });
    }

    [Test]
    public void GameEvent_NoLocaleFile_NaAsTheParserReadsIt() {
        using M2dReader reader = Pack(("table/Server/NA/GameEvent.xml", Events(1)));
        var parser = new ServerTableParser(reader);
        Assert.Multiple(() => {
            Assert.That(ServerRegionTables.RegionPath(reader, "KR", ServerRegionTables.GameEventFile), Is.EqualTo("table/Server/NA/GameEvent.xml"));
            Assert.That(ServerRegionTables.GameEvents(reader, parser, "KR").Select(e => e.Id),
                Is.EqualTo(parser.ParseGameEvent().Select(e => e.Id)));
        });
    }

    [Test]
    public void ShopBeauty_LocaleFolderFirst() {
        using M2dReader reader = Pack(("table/Server/KR/shop_beauty.xml", Hair(501, false)), ("table/Server/NA/shop_beauty.xml", Hair(500, false)));
        var parser = new ServerTableParser(reader);
        Assert.Multiple(() => {
            Assert.That(ServerRegionTables.ShopBeauty(reader, parser, "KR").Select(e => e.ShopId), Is.EqualTo(new[] { 501 }));
            Assert.That(ServerRegionTables.ShopBeauty(reader, parser, "NA").Select(e => e.ShopId), Is.EqualTo(new[] { 500 }));
        });
    }

    // The one KMS row change: the KR special-hair file keeps the hair the NA file comments out.
    [Test]
    public void SpecialHair_KrKeepsTheRowsNaCommentsOut() {
        using M2dReader reader = Pack(("table/Server/KR/shop_beautySpecialHair.xml", Hair(508, false)),
            ("table/Server/NA/shop_beautySpecialHair.xml", Hair(508, true)));
        var parser = new ServerTableParser(reader);
        int[] Items(string locale) => ServerRegionTables.SpecialHair(reader, parser, locale).Single().ShopBeauty.itemGroup.Single().item.Select(item => item.id).ToArray();
        Assert.Multiple(() => {
            Assert.That(Items("KR"), Is.EqualTo(new[] { 10200230, 10200229 }));
            Assert.That(Items("NA"), Is.EqualTo(new[] { 10200229 }));
            Assert.That(Items("NA"), Is.EqualTo(parser.ParseShopBeautySpecialHair().Single().ShopBeauty.itemGroup.Single().item.Select(item => item.id)));
        });
    }

    [Test]
    public void OxQuiz_KmsSetOnKrInKoreanOnly() {
        using M2dReader reader = Pack(("table/Server/OxQuiz.xml", Quiz(1, 9)), ("table/Server/OxQuiz_KR.xml", Quiz(2, 1)));
        var parser = new ServerTableParser(reader);
        int[] Ids(string locale, string language) => ServerRegionTables.OxQuiz(reader, parser, locale, language).Select(q => q.Id).ToArray();
        Assert.Multiple(() => {
            Assert.That(Ids("KR", "kr"), Is.EqualTo(new[] { 2 }));
            Assert.That(Ids("KR", "en"), Is.EqualTo(new[] { 1 }));
            Assert.That(Ids("NA", "kr"), Is.EqualTo(new[] { 1 }));
            Assert.That(Ids("NA", "en"), Is.EqualTo(parser.ParseOxQuiz().Select(q => q.Id)));
        });
    }

    [Test]
    public void OxQuiz_NoKmsSet_English() {
        using M2dReader reader = Pack(("table/Server/OxQuiz.xml", Quiz(1, 9)));
        Assert.That(ServerRegionTables.OxQuizPath(reader, "KR", "kr"), Is.EqualTo(ServerRegionTables.OxQuizFile));
    }

    // Only a name in the region folder counts; a file whose name merely ends the same does not.
    [Test]
    public void RegionPath_ExactName() {
        using M2dReader reader = Pack(("table/Server/KR/old_GameEvent.xml", Events(3)), ("table/Server/NA/GameEvent.xml", Events(1)));
        Assert.That(ServerRegionTables.RegionPath(reader, "KR", ServerRegionTables.GameEventFile), Is.EqualTo("table/Server/NA/GameEvent.xml"));
    }
}

// Cite on the real data (MS2_DATA_FOLDER with Server.m2d and Xml.m2d, LOCALE; MS2_PLAYED_CLIENT_XML when set): the
// ingest's beauty shops hold, per special-hair shop, exactly the items of the LOCALE folder's shop_beautySpecialHair.xml
// (NA when the pack has no LOCALE copy), read here with XmlDocument apart from the reader under test. On the KMS pack
// (KR) that is the 9 hairs more than the NA copy; on an NA pack the NA file as before. OX: a KR mapper in Korean reads
// the KMS set (levels 1-5, the OX map's PickQuiz levels). Assert.Ignore without the data.
[NonParallelizable]
public class ServerRegionTablesDataTests {
    private static readonly int[] KmsHairs = [10200230, 10200231, 10200247, 10200248, 10200251, 10200252, 10200259, 10200264, 10200265];

    [Test]
    public void SpecialHairShops_AreTheLocaleFilesRows() {
        using RegionData data = RegionData.Open();
        var mapper = new ServerTableMapper(data.Server, data.Xml, data.Played);
        var table = (BeautyShopTable) typeof(ServerTableMapper).GetMethod("ParseBeautyShops", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(mapper, null)!;

        string kr = $"table/Server/{data.Locale}/shop_beautySpecialHair.xml";
        string file = data.Server.Files.Any(entry => entry.Name == kr) ? kr : "table/Server/NA/shop_beautySpecialHair.xml";
        var doc = new XmlDocument();
        doc.LoadXml(data.Server.GetString(data.Server.Files.First(entry => entry.Name == file)));
        var expected = new Dictionary<int, int[]>();
        foreach (XmlElement shop in doc.DocumentElement!.SelectNodes("shop")!.Cast<XmlElement>()) {
            expected[int.Parse(shop.GetAttribute("shopID"))] = shop.SelectNodes(".//item")!.Cast<XmlElement>().Select(item => int.Parse(item.GetAttribute("id"))).Order().ToArray();
        }
        Assert.That(expected, Is.Not.Empty);
        Assert.Multiple(() => {
            foreach ((int shopId, int[] items) in expected) {
                Assert.That(table.Entries.ContainsKey(shopId), Is.True, $"shop {shopId}");
                BeautyShopMetadata shop = table.Entries[shopId];
                Assert.That(shop.Items.Select(item => item.Id).Concat(shop.ItemGroups.SelectMany(group => group.Items).Select(item => item.Id)).Order(),
                    Is.EqualTo(items), $"shop {shopId} ({file})");
            }
            if (data.Locale == "KR" && file == kr) {
                int[] all = table.Entries.Values.SelectMany(shop => shop.ItemGroups.SelectMany(group => group.Items)).Select(item => item.Id).ToArray();
                Assert.That(all, Is.SupersetOf(KmsHairs), "the KMS special hairs");
            }
        });
    }

    [Test]
    public void OxQuiz_KrInKorean_KmsSet() {
        using RegionData data = RegionData.Open();
        if (data.Locale != "KR") {
            Assert.Ignore("the KMS OX set is read on a KR ingest only");
        }
        var mapper = new ServerTableMapper(data.Server, data.Xml, data.Played);
        // the mapper's LANGUAGE (set by name so this cite builds against an ingest without it, where it fails)
        FieldInfo? language = typeof(ServerTableMapper).GetField("language", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.That(language, Is.Not.Null, "the mapper has no LANGUAGE for the OX set");
        language!.SetValue(mapper, "kr");
        var table = (OxQuizTable) typeof(ServerTableMapper).GetMethod("ParseOxQuizTable", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(mapper, null)!;
        var doc = new XmlDocument();
        doc.LoadXml(data.Server.GetString(data.Server.Files.First(entry => entry.Name == "table/Server/OxQuiz_KR.xml")));
        int[] ids = doc.DocumentElement!.SelectNodes("OxQuiz")!.Cast<XmlElement>().Select(quiz => int.Parse(quiz.GetAttribute("quizID"))).ToArray();
        Assert.Multiple(() => {
            Assert.That(table.Entries.Keys.Order(), Is.EqualTo(ids.Order()));
            Assert.That(table.Entries.Values.Select(entry => entry.Level).Distinct().Order(), Is.EqualTo(new[] { 1, 2, 3, 4, 5 }));
        });
    }

    // MS2_DATA_FOLDER's packs with the ingest's filter (PlayedClientData without the played client: it is optional here).
    private sealed class RegionData : System.IDisposable {
        public string Locale { get; private init; } = "";
        public M2dReader Xml { get; private init; } = null!;
        public M2dReader Server { get; private init; } = null!;
        public M2dReader? Played { get; private init; }
        private Dictionary<string, int> features = new();

        public static RegionData Open() {
            string? folder = System.Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
            if (string.IsNullOrEmpty(folder) || !System.IO.File.Exists(Path.Combine(folder, "Xml.m2d")) || !System.IO.File.Exists(Path.Combine(folder, "Server.m2d"))) {
                Assert.Ignore("MS2_DATA_FOLDER is not set to a data folder with Xml.m2d and Server.m2d");
            }
            Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
            Assert.That(FeatureLevels.TryReadEnv(System.Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
            string? playedPath = Maple2.Model.Metadata.ClientPriceConstants.PackOption(System.Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML"));
            Dictionary<string, int> features = M2dXmlGenerator.FeatureLocaleFilter.Features;
            var xml = new M2dReader(Path.Combine(folder!, "Xml.m2d"));
            M2dReader? played = playedPath != null && System.IO.File.Exists(playedPath) ? new M2dReader(playedPath) : null;
            Filter.Load(xml, locale, env);
            FeatureLevels.Apply();
            if (played != null && FeatureLevels.PlayedEnabled(played, locale, env, out int _) is { } enabled) {
                M2dXmlGenerator.FeatureLocaleFilter.Features = enabled;
            }
            PackTables.Load(xml, locale);
            return new RegionData {
                Locale = locale, Xml = xml, Server = new M2dReader(Path.Combine(folder!, "Server.m2d")), Played = played, features = features,
            };
        }

        public void Dispose() {
            M2dXmlGenerator.FeatureLocaleFilter.Features = features;
            Xml.Dispose();
            Server.Dispose();
            Played?.Dispose();
        }
    }
}
