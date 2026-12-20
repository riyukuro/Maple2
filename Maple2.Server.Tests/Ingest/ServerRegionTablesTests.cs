using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Serialization;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser;
using Maple2.File.Parser.Tools;
using Maple2.File.Parser.Xml.Table.Server;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// ServerRegionTables: the server pack's region files (table/Server/<region>/) are read from the LOCALE folder first,
// then NA; the OX quiz set is the KMS one on a KR ingest, in Korean (LANGUAGE kr) or in the fork's English text (en).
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
    public void OxQuiz_KmsSetOnKrInKoreanOrEnglish() {
        using M2dReader reader = Pack(("table/Server/OxQuiz.xml", Quiz(1, 9)), ("table/Server/OxQuiz_KR.xml", Quiz(2, 1)));
        var parser = new ServerTableParser(reader);
        int[] Ids(string locale, string language) => ServerRegionTables.OxQuiz(reader, parser, locale, language).Select(q => q.Id).ToArray();
        Assert.Multiple(() => {
            Assert.That(ServerRegionTables.OxQuizPath(reader, "KR", "kr"), Is.EqualTo(ServerRegionTables.OxQuizKrFile));
            Assert.That(ServerRegionTables.OxQuizPath(reader, "KR", "en"), Is.EqualTo(ServerRegionTables.OxQuizEnFile));
            Assert.That(ServerRegionTables.OxQuizPath(reader, "KR", "de"), Is.EqualTo(ServerRegionTables.OxQuizFile));
            Assert.That(ServerRegionTables.OxQuizPath(reader, "NA", "en"), Is.EqualTo(ServerRegionTables.OxQuizFile));
            Assert.That(ServerRegionTables.OxQuizPath(reader, "NA", "kr"), Is.EqualTo(ServerRegionTables.OxQuizFile));
            Assert.That(Ids("KR", "kr"), Is.EqualTo(new[] { 2 }));
            Assert.That(Ids("KR", "de"), Is.EqualTo(new[] { 1 }));
            Assert.That(Ids("NA", "kr"), Is.EqualTo(new[] { 1 }));
            Assert.That(Ids("NA", "en"), Is.EqualTo(parser.ParseOxQuiz().Select(q => q.Id)));
            // the English KMS text is checked against the pack's KMS file: a pack whose set is not the one the text was
            // written for is refused (this pack has one question, the text has 2132)
            Assert.Throws<InvalidDataException>(() => ServerRegionTables.OxQuiz(reader, parser, "KR", "en"));
        });
    }

    [Test]
    public void OxQuiz_NoKmsSet_English() {
        using M2dReader reader = Pack(("table/Server/OxQuiz.xml", Quiz(1, 9)));
        Assert.Multiple(() => {
            Assert.That(ServerRegionTables.OxQuizPath(reader, "KR", "kr"), Is.EqualTo(ServerRegionTables.OxQuizFile));
            Assert.That(ServerRegionTables.OxQuizPath(reader, "KR", "en"), Is.EqualTo(ServerRegionTables.OxQuizFile));
        });
    }

    internal static List<OxQuiz> Rows(string xml) {
        var root = (OxQuizRoot) new XmlSerializer(typeof(OxQuizRoot)).Deserialize(new StringReader(xml))!;
        return root.OxQuiz;
    }

    internal static string Row(int id, int level, int answer, string text = "q", int category = 1, string? answerText = null) =>
        $"<OxQuiz quizID=\"{id}\" categoryID=\"{category}\" categoryStr=\"c\" quizStr=\"{text}\" level=\"{level}\" answer=\"{answer}\" answerStr=\"{answerText ?? (text.Length > 0 ? "a" : "")}\" />";

    // Hangul (jamo, compatibility jamo, syllables) or Han characters, by code point range.
    internal static bool HasKorean(string text) => text.Any(c => c is >= (char) 0x1100 and <= (char) 0x11ff or >= (char) 0x3130 and <= (char) 0x318f or >= (char) 0xac00 and <= (char) 0xd7af or >= (char) 0x4e00 and <= (char) 0x9fff);

    private static List<OxQuiz> Set(params string[] rows) => Rows("<ms2>" + string.Concat(rows) + "</ms2>");

    // The check of the English rows against the KMS ones: it takes the same set and refuses a dropped row, a flipped
    // answer, a wrong level, an extra or repeated id and an empty text.
    [Test]
    public void OxQuizEnglish_CheckAgainstKmsSet() {
        List<OxQuiz> kms = Set(Row(1, 1, 1), Row(2, 3, 0), Row(3, 5, 1));
        Assert.Multiple(() => {
            Assert.DoesNotThrow(() => ServerRegionTables.CheckOxQuizEnglish(kms, Set(Row(3, 5, 1), Row(1, 1, 1), Row(2, 3, 0))), "the same rows in another order");
            Assert.That(() => ServerRegionTables.CheckOxQuizEnglish(kms, Set(Row(1, 1, 1), Row(3, 5, 1))), Throws.TypeOf<InvalidDataException>().With.Message.Contains("id 2 has no English row"), "dropped row");
            Assert.That(() => ServerRegionTables.CheckOxQuizEnglish(kms, Set(Row(1, 1, 0), Row(2, 3, 0), Row(3, 5, 1))), Throws.TypeOf<InvalidDataException>().With.Message.Contains("id 1 answers"), "flipped answer");
            Assert.That(() => ServerRegionTables.CheckOxQuizEnglish(kms, Set(Row(1, 1, 1), Row(2, 4, 0), Row(3, 5, 1))), Throws.TypeOf<InvalidDataException>().With.Message.Contains("id 2 is level 4"), "wrong level");
            Assert.That(() => ServerRegionTables.CheckOxQuizEnglish(kms, Set(Row(1, 1, 1), Row(2, 3, 0), Row(3, 5, 1), Row(4, 1, 1))), Throws.TypeOf<InvalidDataException>().With.Message.Contains("id 4 is in the English rows"), "extra row");
            Assert.That(() => ServerRegionTables.CheckOxQuizEnglish(kms, Set(Row(1, 1, 1), Row(1, 1, 1), Row(2, 3, 0), Row(3, 5, 1))), Throws.TypeOf<InvalidDataException>().With.Message.Contains("appears twice"), "repeated row");
            Assert.That(() => ServerRegionTables.CheckOxQuizEnglish(kms, Set(Row(1, 1, 1), Row(2, 3, 0), Row(3, 5, 1, ""))), Throws.TypeOf<InvalidDataException>().With.Message.Contains("no English text"), "empty text");
            Assert.That(() => ServerRegionTables.CheckOxQuizEnglish(kms, Set(Row(1, 1, 1), Row(2, 3, 0, category: 2), Row(3, 5, 1))), Throws.TypeOf<InvalidDataException>().With.Message.Contains("id 2 is category 2 in English and 1 in the KMS set"), "wrong category");
            List<OxQuiz> broken = Set(Row(1, 1, 1, "one\\ntwo", answerText: "x\\ny"), Row(2, 3, 0), Row(3, 5, 1));
            Assert.DoesNotThrow(() => ServerRegionTables.CheckOxQuizEnglish(broken, Set(Row(1, 1, 1, "un\\ndeux", answerText: "a\\nb"), Row(2, 3, 0), Row(3, 5, 1))), "the same line breaks");
            Assert.That(() => ServerRegionTables.CheckOxQuizEnglish(broken, Set(Row(1, 1, 1, "one two", answerText: "x\\ny"), Row(2, 3, 0), Row(3, 5, 1))), Throws.TypeOf<InvalidDataException>().With.Message.Contains("id 1 has 0 and 1 line breaks"), "question line break lost");
            Assert.That(() => ServerRegionTables.CheckOxQuizEnglish(broken, Set(Row(1, 1, 1, "one\\ntwo", answerText: "x y"), Row(2, 3, 0), Row(3, 5, 1))), Throws.TypeOf<InvalidDataException>().With.Message.Contains("id 1 has 1 and 0 line breaks"), "answer line break lost");
            Assert.That(() => ServerRegionTables.CheckOxQuizEnglish(kms, Set(Row(1, 1, 1, "a\\nb"), Row(2, 3, 0), Row(3, 5, 1))), Throws.TypeOf<InvalidDataException>().With.Message.Contains("id 1 has 1 and 0 line breaks"), "line break added");
        });
    }

    // The embedded text needs no data: 2132 rows, each id once, levels 1-5, English category names, and no Korean
    // (Hangul or Hanja) anywhere.
    [Test]
    public void OxQuizEnglish_EmbeddedFile() {
        string xml = ServerRegionTables.ReadOxQuizEn();
        List<OxQuiz> rows = Rows(xml);
        Assert.Multiple(() => {
            Assert.That(rows, Has.Count.EqualTo(2132));
            Assert.That(rows.Select(r => r.quizID).Distinct().Count(), Is.EqualTo(rows.Count));
            Assert.That(rows.Select(r => r.level).Distinct().Order(), Is.EqualTo(new[] { 1, 2, 3, 4, 5 }));
            Assert.That(rows.Select(r => r.categoryStr).Distinct().Order(), Is.EqualTo(new[] { "Culture and Art", "General Knowledge", "History", "IT", "MapleStory 2", "Math", "Science", "Society" }));
            Assert.That(rows.Where(r => string.IsNullOrWhiteSpace(r.quizStr) || string.IsNullOrWhiteSpace(r.answerStr)), Is.Empty);
            Assert.That(HasKorean(xml), Is.False, "Korean text in the English file");
        });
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

    // The KMS data: every question of OxQuiz_KR has exactly one English row, with the same level and answer, and an
    // ingest with LANGUAGE en builds the table from them.
    [Test]
    public void OxQuiz_KrInEnglish_KmsSet() {
        using RegionData data = RegionData.Open();
        if (data.Locale != "KR") {
            Assert.Ignore("the KMS OX set is read on a KR ingest only");
        }
        var mapper = new ServerTableMapper(data.Server, data.Xml, data.Played, language: "en");
        var table = (OxQuizTable) typeof(ServerTableMapper).GetMethod("ParseOxQuizTable", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(mapper, null)!;
        List<OxQuiz> kms = ServerRegionTablesTests.Rows(data.Server.GetString(data.Server.Files.First(entry => entry.Name == "table/Server/OxQuiz_KR.xml")));
        List<OxQuiz> english = ServerRegionTablesTests.Rows(ServerRegionTables.ReadOxQuizEn());
        Assert.Multiple(() => {
            Assert.That(kms, Has.Count.EqualTo(2132));
            Assert.That(english.Select(r => r.quizID).Order(), Is.EqualTo(kms.Select(r => r.quizID).Order()), "each KMS id has exactly one English row");
            Assert.That(english.Select(r => r.quizID).Distinct().Count(), Is.EqualTo(english.Count));
            foreach (OxQuiz row in kms) {
                OxQuiz en = english.Single(r => r.quizID == row.quizID);
                Assert.That((en.level, en.answer, en.categoryID), Is.EqualTo((row.level, row.answer, row.categoryID)), $"id {row.quizID}");
                Assert.That((LineBreaks(en.quizStr), LineBreaks(en.answerStr)), Is.EqualTo((LineBreaks(row.quizStr), LineBreaks(row.answerStr))), $"line breaks of id {row.quizID}");
            }
            Assert.That(table.Entries.Keys.Order(), Is.EqualTo(kms.Select(r => r.quizID).Order()));
            Assert.That(table.Entries.Values.Any(entry => ServerRegionTablesTests.HasKorean(entry.Question + entry.Answer + entry.Category)), Is.False, "Korean text in an English ingest");
            // the same three mutations the check refuses on this set: a dropped row, a flipped answer, a wrong level
            Assert.Throws<InvalidDataException>(() => ServerRegionTables.CheckOxQuizEnglish(kms, english.Skip(1).ToList()));
            Assert.Throws<InvalidDataException>(() => ServerRegionTables.CheckOxQuizEnglish(kms.Select(r => r.quizID == 1 ? Flip(r) : r).ToList(), english));
            Assert.Throws<InvalidDataException>(() => ServerRegionTables.CheckOxQuizEnglish(kms.Select(r => r.quizID == 1 ? Relevel(r) : r).ToList(), english));
            // and the category and the line breaks: the first KMS row with a line break loses it in English
            Assert.Throws<InvalidDataException>(() => ServerRegionTables.CheckOxQuizEnglish(kms.Select(r => r.quizID == 1 ? Recategory(r) : r).ToList(), english));
            OxQuiz withBreak = kms.First(r => LineBreaks(r.quizStr) + LineBreaks(r.answerStr) > 0);
            Assert.Throws<InvalidDataException>(() => ServerRegionTables.CheckOxQuizEnglish(kms, english.Select(r => r.quizID == withBreak.quizID ? Unbroken(r) : r).ToList()));
        });
    }

    private static int LineBreaks(string text) => text.Split("\\n").Length - 1;

    // A copy of a row with one field changed; every other field keeps its value, so a mutation trips only its own check.
    private static OxQuiz With(OxQuiz row, int? level = null, bool? answer = null, int? category = null, string? quizStr = null, string? answerStr = null) =>
        ServerRegionTablesTests.Rows("<ms2>" + new XElement("OxQuiz",
            new XAttribute("quizID", row.quizID), new XAttribute("categoryID", category ?? row.categoryID), new XAttribute("categoryStr", row.categoryStr),
            new XAttribute("quizStr", quizStr ?? row.quizStr), new XAttribute("level", level ?? row.level), new XAttribute("answer", (answer ?? row.answer) ? 1 : 0),
            new XAttribute("answerStr", answerStr ?? row.answerStr)) + "</ms2>").Single();

    private static OxQuiz Flip(OxQuiz row) => With(row, answer: !row.answer);

    private static OxQuiz Relevel(OxQuiz row) => With(row, level: row.level % 5 + 1);

    private static OxQuiz Recategory(OxQuiz row) => With(row, category: row.categoryID + 1);

    private static OxQuiz Unbroken(OxQuiz row) => With(row, quizStr: row.quizStr.Replace("\\n", " "), answerStr: row.answerStr.Replace("\\n", " "));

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
