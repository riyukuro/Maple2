using System.Xml;
using System.Xml.Serialization;
using M2dXmlGenerator;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.Parser;
using Maple2.File.Parser.Tools;

namespace Maple2.File.Ingest.Helpers;

// The tables whose rows the player's client reads from its own data and shows or acts on (a price, an offer, what an
// item does), so the server has to hold the same rows. With LOCALE over another region's data pack they come from the
// played client (MS2_PLAYED_CLIENT_XML), else, or when that client has no such file, from the data pack. A mapper reads
// them through this class only, and only a table named in All can be read: the ingest tests go over All and compare the
// stored ids with the ids the played client shows.
public sealed class PlayedTables {
    public enum Take {
        // The played client's table alone. For a table without a server column
        // the ingest reads: a row only the pack has goes, the client
        // has no such row to show or to ask for.
        Whole,
        // The played client's rows and values over the pack's (ClientListedRows.Read). For a table with columns only the
        // pack has: those stay, and so does a row only the pack has.
        Merged,
        // The pack's rows as they are, and the rows only the played client has. For a table whose rows the pack has with
        // server columns inside child elements.
        Added,
    }

    // Rows: the path of the rows below the root and Key the attribute that names one (null: no such id, the table is
    // compared by its own test).
    public sealed record Table(string File, Take Take, string? Rows, string? Key);

    public static readonly IReadOnlyList<Table> All = [
        new("autoactionpricepackage.xml", Take.Whole, "package", "id"),
        new("colorpalette.xml", Take.Whole, "colorPalette", "id"),
        new("dungeonconfig.xml", Take.Whole, "DungeonConfig/MissionRank/group", "id"),
        new("fame.xml", Take.Whole, null, null),
        new("famedef.xml", Take.Whole, null, null),
        new("famelog.xml", Take.Whole, null, null),
        new("famepickmethod.xml", Take.Whole, null, null),
        new("fishingrod.xml", Take.Whole, "rod", "rodCode"),
        new("guildbuff.xml", Take.Whole, "guildBuff", "id"),
        new("guildnpc.xml", Take.Whole, null, null),
        new("itemlapenshardupgrade.xml", Take.Whole, "key", "ItemId"),
        new("itemremakescroll.xml", Take.Whole, "remakeScroll", "id"),
        new("itemsocket.xml", Take.Whole, "itemSocket", "id"),
        new("nametagsymbol.xml", Take.Whole, "symbol", "id"),
        new("newworldmap.xml", Take.Whole, null, null),
        new("rewardcontent.xml", Take.Whole, "v", "rewardID"),
        new("rewardcontentexpstatictable.xml", Take.Whole, null, null),
        new("rewardcontentitemtable.xml", Take.Whole, "table", "itemTableID"),
        new("rewardcontentmesostatictable.xml", Take.Whole, null, null),
        new("rewardcontentmesotable.xml", Take.Whole, null, null),
        new("shop_beautycoupon.xml", Take.Whole, "shop", "shopID"),
        new("vipbenefiteffecttable.xml", Take.Whole, "benefit", "effectID"),
        new("vipbenefititemtable.xml", Take.Whole, "benefit", "id"),
        new("vipgoodstable.xml", Take.Whole, "goods", "id"),
        new("petproperty.xml", Take.Merged, "pets", "code"),
        new("interactobject.xml", Take.Added, "interact", "id"),
    ];

    private readonly M2dReader pack;
    private readonly M2dReader? played;
    private readonly string language;
    private readonly TableParser packParser;
    private TableParser? playedParser;

    public PlayedTables(M2dReader pack, M2dReader? played, string language, TableParser packParser) {
        this.pack = pack;
        this.played = played;
        this.language = language;
        this.packParser = packParser;
    }

    // The parser over the client that has the table: its Parse method then reads that client's file.
    public TableParser Parser(string file) {
        Find(file, Take.Whole);
        if (!FromPlayed(file)) {
            return packParser;
        }
        return playedParser ??= PackTables.NewParser(played!, language, M2dXmlGenerator.FeatureLocaleFilter.Locale);
    }

    // Whether the client that Parser(file) reads also has the file at this path.
    public bool HasFile(string file, string path) =>
        (FromPlayed(file) ? played! : pack).Files.Any(entry => entry.Name.Equals(path, StringComparison.OrdinalIgnoreCase));

    // Whether the rows Parser(file) reads are the ones the player's client shows: the played client's own, or the pack's
    // when the pack is of the client's region. A pack of another region can hold other values.
    public bool ClientRows(string file) => FromPlayed(file) || PackIsClients;

    public static bool PackIsClients => string.Equals(FeatureLocaleFilter.Locale, PackTables.Locale, StringComparison.OrdinalIgnoreCase);

    // The same file as a document.
    public XmlDocument Document(string file) {
        Find(file, Take.Whole);
        return FromPlayed(file)
            ? ClientListedRows.PlayedTable(played, M2dXmlGenerator.FeatureLocaleFilter.Locale, file)!
            : pack.GetXmlDocument(ClientListedRows.PackEntry(pack, file));
    }

    // The parser's root type T over the pack's rows with the played client's rows and values laid over them.
    public static T Merged<T>(M2dReader pack, M2dReader? played, string file, Func<string, string> sanitize, out ClientListedRows.Counts? counts) where T : class {
        Table table = Find(file, Take.Merged);
        return ClientListedRows.Read<T>(pack, played, file, table.Rows!, table.Key!, sanitize, out counts);
    }

    // The pack's table with the available rows only the played client has after its own rows.
    public XmlDocument WithMissing(string file, Func<string, string> sanitize) {
        Table table = Find(file, Take.Added);
        var document = new XmlDocument();
        document.LoadXml(sanitize(pack.GetString(ClientListedRows.PackEntry(pack, file))));
        XmlDocument? client = ClientListedRows.PlayedTableForLocale(played, file, sanitize);
        if (client == null) {
            return document;
        }
        HashSet<string> known = document.DocumentElement!.SelectNodes(table.Rows!)!.OfType<XmlElement>()
            .Where(ClientListedRows.Available).Select(row => row.GetAttribute(table.Key!)).ToHashSet();
        List<XmlElement> missing = client.DocumentElement!.SelectNodes(table.Rows!)!.OfType<XmlElement>()
            .Where(row => ClientListedRows.Available(row) && !known.Contains(row.GetAttribute(table.Key!))).ToList();
        foreach (XmlElement row in missing) {
            document.DocumentElement!.AppendChild(document.ImportNode(row, true));
        }
        Console.WriteLine($"{file}: {missing.Count} rows only the played client has: {string.Join(", ", missing.Select(row => row.GetAttribute(table.Key!)))}");
        return document;
    }

    public static T Deserialize<T>(XmlDocument document) where T : class {
        using var reader = new XmlNodeReader(document);
        return (T) new XmlSerializer(typeof(T)).Deserialize(reader)!;
    }

    // Whether the played client's own file is the one to read: LOCALE is not the pack's region and it has the file at
    // the path the parser reads (table/<region>/<file> where the pack has the table in its region's folder).
    private bool FromPlayed(string file) {
        string locale = M2dXmlGenerator.FeatureLocaleFilter.Locale;
        if (played == null || string.Equals(locale, PackTables.Locale, StringComparison.OrdinalIgnoreCase)) {
            return false;
        }
        PackFileEntry? entry = pack.Files.FirstOrDefault(packFile => packFile.Name == $"table/{PackTables.Locale.ToLowerInvariant()}/{file}");
        string path = entry == null ? $"table/{file}" : $"table/{locale.ToLowerInvariant()}/{file}";
        return played.Files.Any(playedFile => playedFile.Name == path);
    }

    private static Table Find(string file, Take take) => All.FirstOrDefault(table => table.File == file && table.Take == take)
        ?? throw new ArgumentException($"{file} is not in {nameof(PlayedTables)}.{nameof(All)} as {take}");
}
