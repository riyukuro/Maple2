using System.Xml;
using System.Xml.Serialization;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.Parser;
using Maple2.File.Parser.Tools;
using Maple2.File.Parser.Xml.Table.Server;

namespace Maple2.File.Ingest.Helpers;

// The server pack keeps a copy of some tables per region under table/Server/<region>/ (KR, NA, CN). The parser reads
// three of them from the NA folder only (GameEvent, shop_beauty, shop_beautySpecialHair). These reads take the
// LOCALE folder first and fall back to NA, the same order as the fork's other region reads (ReadServerDocument,
// the WorldChampionBase read). When the picked file is the NA one the parser's own method runs, so an NA ingest
// reads exactly what it read before; another region's file is read the same way the parser reads its NA file.
//
// In the KMS server pack the KR and NA copies of GameEvent and shop_beauty are the same bytes. shop_beautySpecialHair
// differs: the NA copy comments out the rows of 9 hairs that the KR copy (and the KMS client's item data) has.
//
// OX quiz: table/Server/OxQuiz.xml is the English set (levels 1-10). OxQuiz_KR.xml is the KMS set (levels 1-5, the
// levels the OX map's trigger asks: PickQuiz 1..5), with Korean question text that the server sends as it is. It is
// read only on a KR ingest whose LANGUAGE is kr. On a KR ingest whose LANGUAGE is en the KMS questions are read in
// the fork's own English text, ServerData/OxQuiz_EN.xml (embedded in the ingest, written by the fork, not part of the
// server pack and not in the data set's manifest): the same ids, levels and answers as OxQuiz_KR.xml, checked against
// the pack's file at every ingest. Any other ingest keeps table/Server/OxQuiz.xml.
public static class ServerRegionTables {
    public const string GameEventFile = "GameEvent.xml";
    public const string ShopBeautyFile = "shop_beauty.xml";
    public const string SpecialHairFile = "shop_beautySpecialHair.xml";
    public const string OxQuizFile = "table/Server/OxQuiz.xml";
    public const string OxQuizKrFile = "table/Server/OxQuiz_KR.xml";
    // The fork-written English text of the KMS set: an embedded resource of this assembly (ServerData/OxQuiz_EN.xml).
    public const string OxQuizEnFile = "ServerData/OxQuiz_EN.xml";

    private static readonly XmlSerializer GameEventSerializer = new(typeof(GameEventRoot));
    private static readonly XmlSerializer ShopBeautySerializer = new(typeof(ShopBeautyRoot));
    private static readonly XmlSerializer OxQuizSerializer = new(typeof(OxQuizRoot));

    // The region file to read: on a KR ingest table/Server/KR/<name> when the pack has it, else (and on every other
    // locale) the NA one, as before. Only the KR copies were compared with the NA ones (the KMS server's own tables);
    // the pack's other region folders (CN and so on) are not read.
    public static string RegionPath(M2dReader reader, string locale, string name) {
        string path = $"table/Server/KR/{name}";
        if (locale == "KR" && Find(reader, path) != null) {
            return path;
        }
        return NaPath(name);
    }

    public static string NaPath(string name) => $"table/Server/NA/{name}";

    // The OX quiz file: the KMS set on a KR ingest, in Korean (LANGUAGE kr) or in the fork's English text (LANGUAGE
    // en); every other ingest gets the pack's English set.
    public static string OxQuizPath(M2dReader reader, string locale, string language) {
        if (locale == "KR" && Find(reader, OxQuizKrFile) != null) {
            if (language == "kr") {
                return OxQuizKrFile;
            }
            if (language == "en") {
                return OxQuizEnFile;
            }
        }
        return OxQuizFile;
    }

    // ServerTableParser.ParseGameEvent, from the region file.
    public static IEnumerable<(int Id, GameEvent GameEvent)> GameEvents(M2dReader reader, ServerTableParser parser, string locale) {
        string path = RegionPath(reader, locale, GameEventFile);
        if (path == NaPath(GameEventFile)) {
            return parser.ParseGameEvent();
        }
        var root = (GameEventRoot) GameEventSerializer.Deserialize(reader.GetXmlReader(Find(reader, path)!))!;
        return root.gameEvent.Select(data => (data.gameEventID, data)).ToList();
    }

    // ServerTableParser.ParseShopBeauty, from the region file.
    public static IEnumerable<(int ShopId, ShopBeauty ShopBeauty)> ShopBeauty(M2dReader reader, ServerTableParser parser, string locale) {
        string path = RegionPath(reader, locale, ShopBeautyFile);
        if (path == NaPath(ShopBeautyFile)) {
            return parser.ParseShopBeauty();
        }
        var root = (ShopBeautyRoot) ShopBeautySerializer.Deserialize(reader.GetXmlReader(Find(reader, path)!))!;
        return root.shop.Select(shop => (shop.shopID, shop)).ToList();
    }

    // ServerTableParser.ParseShopBeautySpecialHair, from the region file.
    public static IEnumerable<(int ShopId, ShopBeauty ShopBeauty)> SpecialHair(M2dReader reader, ServerTableParser parser, string locale) {
        string path = RegionPath(reader, locale, SpecialHairFile);
        if (path == NaPath(SpecialHairFile)) {
            return parser.ParseShopBeautySpecialHair();
        }
        var root = (ShopBeautyRoot) ShopBeautySerializer.Deserialize(SanitizedReader(reader, path))!;
        return root.shop.Select(shop => (shop.shopID, shop)).ToList();
    }

    // ServerTableParser.ParseOxQuiz, from the picked file.
    public static IEnumerable<(int Id, OxQuiz Quiz)> OxQuiz(M2dReader reader, ServerTableParser parser, string locale, string language) {
        string path = OxQuizPath(reader, locale, language);
        if (path == OxQuizFile) {
            return parser.ParseOxQuiz();
        }
        var krRoot = (OxQuizRoot) OxQuizSerializer.Deserialize(SanitizedReader(reader, OxQuizKrFile))!;
        if (path == OxQuizKrFile) {
            return krRoot.OxQuiz.Select(quiz => (quiz.quizID, quiz)).ToList();
        }
        var english = (OxQuizRoot) OxQuizSerializer.Deserialize(XmlReader.Create(new StringReader(Sanitizer.RemoveEmpty(ReadOxQuizEn()))))!;
        CheckOxQuizEnglish(krRoot.OxQuiz, english.OxQuiz);
        return english.OxQuiz.Select(quiz => (quiz.quizID, quiz)).ToList();
    }

    // The embedded English text of the KMS set.
    public static string ReadOxQuizEn() {
        using Stream stream = typeof(ServerRegionTables).Assembly.GetManifestResourceStream(OxQuizEnFile)
                              ?? throw new FileNotFoundException($"{OxQuizEnFile} is not embedded in the ingest");
        using var text = new StreamReader(stream);
        return text.ReadToEnd();
    }

    private static int LineBreaks(string? text) => text == null ? 0 : text.Split("\\n").Length - 1;

    // The English rows must be the KMS set one to one: every id of the pack's file once, no other id, and the same
    // level, answer, category and line breaks on each. A pack whose set changed (a new or removed question, a changed answer or level) is
    // refused rather than served with text that no longer fits it.
    public static void CheckOxQuizEnglish(IReadOnlyCollection<OxQuiz> kms, IReadOnlyCollection<OxQuiz> english) {
        var problems = new List<string>();
        var byId = new Dictionary<int, OxQuiz>();
        foreach (OxQuiz row in english) {
            if (!byId.TryAdd(row.quizID, row)) {
                problems.Add($"id {row.quizID} appears twice in the English rows");
            }
            if (string.IsNullOrWhiteSpace(row.quizStr) || string.IsNullOrWhiteSpace(row.answerStr)) {
                problems.Add($"id {row.quizID} has no English text");
            }
        }
        var seen = new HashSet<int>();
        foreach (OxQuiz row in kms) {
            seen.Add(row.quizID);
            if (!byId.TryGetValue(row.quizID, out OxQuiz? en)) {
                problems.Add($"id {row.quizID} has no English row");
                continue;
            }
            if (en.level != row.level) {
                problems.Add($"id {row.quizID} is level {en.level} in English and {row.level} in the KMS set");
            }
            if (en.answer != row.answer) {
                problems.Add($"id {row.quizID} answers {en.answer} in English and {row.answer} in the KMS set");
            }
            if (en.categoryID != row.categoryID) {
                problems.Add($"id {row.quizID} is category {en.categoryID} in English and {row.categoryID} in the KMS set");
            }
            // The client's quiz dialog turns a literal \n in the text into a line break, so the English text keeps the
            // line breaks of the KMS text, count for count.
            if (LineBreaks(en.quizStr) != LineBreaks(row.quizStr) || LineBreaks(en.answerStr) != LineBreaks(row.answerStr)) {
                problems.Add($"id {row.quizID} has {LineBreaks(en.quizStr)} and {LineBreaks(en.answerStr)} line breaks (question, answer) in English and {LineBreaks(row.quizStr)} and {LineBreaks(row.answerStr)} in the KMS set");
            }
        }
        foreach (int id in byId.Keys.Where(id => !seen.Contains(id))) {
            problems.Add($"id {id} is in the English rows and not in the KMS set");
        }
        if (problems.Count > 0) {
            throw new InvalidDataException($"{OxQuizEnFile} does not match {OxQuizKrFile}: {string.Join("; ", problems.Take(20))}{(problems.Count > 20 ? $" (+{problems.Count - 20} more)" : "")}");
        }
    }

    // The parser's read for the files it cleans first: Sanitizer.RemoveEmpty over the text.
    private static XmlReader SanitizedReader(M2dReader reader, string path) {
        return XmlReader.Create(new StringReader(Sanitizer.RemoveEmpty(reader.GetString(Find(reader, path)!))));
    }

    // An exact name match (any case); the parser's GetEntry matches by name ending, which for these paths finds the
    // same file.
    private static PackFileEntry? Find(M2dReader reader, string path) {
        return reader.Files.FirstOrDefault(file => file.Name.Equals(path, StringComparison.OrdinalIgnoreCase));
    }
}
