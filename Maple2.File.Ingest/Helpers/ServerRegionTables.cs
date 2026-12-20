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
// read only on a KR ingest whose LANGUAGE is kr, so an English server keeps English questions.
public static class ServerRegionTables {
    public const string GameEventFile = "GameEvent.xml";
    public const string ShopBeautyFile = "shop_beauty.xml";
    public const string SpecialHairFile = "shop_beautySpecialHair.xml";
    public const string OxQuizFile = "table/Server/OxQuiz.xml";
    public const string OxQuizKrFile = "table/Server/OxQuiz_KR.xml";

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

    // The OX quiz file: the KMS set on a KR ingest in Korean, else the English set.
    public static string OxQuizPath(M2dReader reader, string locale, string language) {
        if (locale == "KR" && language == "kr" && Find(reader, OxQuizKrFile) != null) {
            return OxQuizKrFile;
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
        var root = (OxQuizRoot) OxQuizSerializer.Deserialize(SanitizedReader(reader, path))!;
        return root.OxQuiz.Select(quiz => (quiz.quizID, quiz)).ToList();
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
