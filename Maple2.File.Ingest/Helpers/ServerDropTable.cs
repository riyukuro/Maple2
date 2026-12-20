using System.Xml;
using System.Xml.Serialization;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using IndividualItemDrop = Maple2.File.Parser.Xml.Table.Server.IndividualItemDrop;
using IndividualItemDropRoot = Maple2.File.Parser.Xml.Table.Server.IndividualItemDropRoot;
using ClientTables = Ms2.Formats.Tables;

namespace Maple2.File.Ingest.Helpers;

// The server pack's monster and box drop table. The community server pack (Server.m2d) began as a KMS server pack;
// later commits replaced or refilled its individualItemDrop_Final.xml with GMS2/NA data and kept the original
// table next to it as individualItemDrop_Final_Backup.xml. MS2_ORIGINAL_DROP_TABLE=1 reads that original instead.
// Both files have the same layout and are read with the parser's own type, so the locale and feature filter is the
// same; only the file differs.
// On the played path (a KR ingest with the played client) today's table is only the fallback: each box the original
// has comes from the original (OriginalBase), and the boxes it lacks keep today's rows.
public static class ServerDropTable {
    public const string Option = "MS2_ORIGINAL_DROP_TABLE";
    public const string TodayFile = "table/Server/individualItemDrop_Final.xml";
    public const string OriginalFile = "table/Server/individualItemDrop_Final_Backup.xml";

    private static readonly XmlSerializer Serializer = new(typeof(IndividualItemDropRoot));

    // Unset, empty, 0 or false: today's table. 1 or true: the original. Anything else stops the ingest, so a typo
    // does not silently ingest the other table.
    public static bool UseOriginal(string? value) {
        return value?.Trim().ToLowerInvariant() switch {
            null or "" or "0" or "false" => false,
            "1" or "true" => true,
            _ => throw new ArgumentException($"{Option} must be 1/true or 0/false, not '{value}'"),
        };
    }

    public static string FileName(bool original) => original ? OriginalFile : TodayFile;

    // The same read as ServerTableParser.ParseIndividualItemDrop (parser 2.3.7), from the given file. GetEntry
    // matches by name ending, and the two names do not end alike, so each finds only its own file.
    public static IEnumerable<(int Id, IndividualItemDrop Box)> Read(M2dReader reader, string file) {
        PackFileEntry? entry = reader.Files.FirstOrDefault(e => e.Name.EndsWith(file));
        if (entry == null) {
            throw new FileNotFoundException($"The server pack has no {file}");
        }
        return Read(reader.GetXmlReader(entry));
    }

    // The same read with the played client's boxes (clientBoxes, read by the client's own reader): first each box
    // whose groups all have a server group with their items takes the client's groups and rows with that server
    // group's roll columns (ClientDropRolls, from the original table, else today's); then the boxes the server's table
    // has no available row for are taken from the client's copy, and each item box the client lists holds the client's
    // groups: from the box in place, the original's or today's box, else the client's own groups (ClientDropBoxes).
    // counts and rolls are null without a client table.
    public static IEnumerable<(int Id, IndividualItemDrop Box)> Read(M2dReader reader, string file, XmlDocument? client, out ClientDropBoxes.Counts? counts,
            Func<string, bool>? itemBox = null, ClientTables.IndividualDropBoxTable.Result? clientBoxes = null) {
        return Read(reader, file, client, out counts, out ClientDropRolls.Counts? _, itemBox, clientBoxes);
    }

    public static IEnumerable<(int Id, IndividualItemDrop Box)> Read(M2dReader reader, string file, XmlDocument? client, out ClientDropBoxes.Counts? counts,
            out ClientDropRolls.Counts? rolls, Func<string, bool>? itemBox = null, ClientTables.IndividualDropBoxTable.Result? clientBoxes = null,
            List<ClientDropRolls.Line>? lines = null) {
        return Read(reader, file, client, out counts, out rolls, out BaseCounts? _, itemBox, clientBoxes, lines);
    }

    // The same, with the drop base's counts (OriginalBase; null when the base is not switched).
    public static IEnumerable<(int Id, IndividualItemDrop Box)> Read(M2dReader reader, string file, XmlDocument? client, out ClientDropBoxes.Counts? counts,
            out ClientDropRolls.Counts? rolls, out BaseCounts? drops, Func<string, bool>? itemBox = null,
            ClientTables.IndividualDropBoxTable.Result? clientBoxes = null, List<ClientDropRolls.Line>? lines = null) {
        counts = null;
        rolls = null;
        drops = null;
        if (client == null) {
            return Read(reader, file);
        }
        XmlDocument server = Document(reader, file) ?? throw new FileNotFoundException($"The server pack has no {file}");
        XmlDocument? original = Document(reader, OriginalFile), today = Document(reader, TodayFile);
        if (file == TodayFile && original != null) {
            drops = OriginalBase(server, original);
        }
        if (clientBoxes != null) {
            rolls = ClientDropRolls.Switch(server, original, today, clientBoxes, ClientListedRows.Available, lines);
        }
        // The bases an item box the client lists may take its box from: the original, then today's (MS2_ORIGINAL_DROP_TABLE=1
        // reads the original only).
        List<XmlDocument> bases = file == TodayFile ? new[] { original, today }.OfType<XmlDocument>().ToList() : [original!];
        counts = ClientDropBoxes.Add(server, client, ClientListedRows.Available, itemBox, bases);
        return Read(new XmlNodeReader(server)).ToList();
    }

    // FromOriginal: boxes whose rows now come from the original table; OriginalOnly: of those, boxes today's table lacks
    // (added at the end). KeptToday: boxes the original lacks, which keep today's rows, counted by id family
    // (KeptByFamily: the first two digits, e.g. 33xxxxxxx).
    public sealed record BaseCounts(int FromOriginal, int OriginalOnly, int KeptToday, IReadOnlyList<(string Family, int Boxes)> KeptByFamily);

    // The drop base on the played path (a KR ingest with MS2_PLAYED_CLIENT_XML): each box of today's table that the
    // original KMS table (OriginalFile) also has takes the original's box, groups, rows and rolls, in today's place;
    // a box only the original has is added; a box the original lacks keeps today's rows. The client's boxes and rolls
    // (ClientDropRolls, ClientDropBoxes) then go on top: an item box the client lists holds what its dialog shows, from
    // whichever table's box matches it, else from the client. Changes today in place.
    public static BaseCounts OriginalBase(XmlDocument today, XmlDocument original) {
        XmlElement root = today.DocumentElement!;
        Dictionary<string, XmlElement> originalBoxes = ById(original, OriginalFile);
        ById(today, TodayFile);
        var kept = new SortedDictionary<string, int>(StringComparer.Ordinal);
        int keptToday = 0, fromOriginal = 0;
        foreach (XmlElement box in DropBoxes(root).ToList()) {
            string id = box.GetAttribute("dropBoxID");
            if (!originalBoxes.Remove(id, out XmlElement? originalBox)) {
                keptToday++;
                string family = id.Length > 2 ? id[..2] + new string('x', id.Length - 2) : id;
                kept[family] = kept.GetValueOrDefault(family) + 1;
                continue;
            }
            root.ReplaceChild(today.ImportNode(originalBox, true), box);
            fromOriginal++;
        }
        // The boxes only the original has, in its order.
        foreach (XmlElement originalBox in DropBoxes(original.DocumentElement!).Where(box => originalBoxes.ContainsKey(box.GetAttribute("dropBoxID")))) {
            root.AppendChild(today.ImportNode(originalBox, true));
        }
        return new BaseCounts(fromOriginal + originalBoxes.Count, originalBoxes.Count, keptToday, kept.Select(pair => (pair.Key, pair.Value)).ToList());
    }

    // The table's boxes by id. The reader keys boxes by id, so an id listed twice has no single meaning: it stops the
    // ingest (neither server table has one).
    private static Dictionary<string, XmlElement> ById(XmlDocument document, string file) {
        var boxes = new Dictionary<string, XmlElement>();
        foreach (XmlElement box in DropBoxes(document.DocumentElement!)) {
            string id = box.GetAttribute("dropBoxID");
            if (!boxes.TryAdd(id, box)) {
                throw new InvalidDataException($"{file} lists dropBox {id} twice");
            }
        }
        return boxes;
    }

    private static IEnumerable<XmlElement> DropBoxes(XmlElement root) => root.ChildNodes.OfType<XmlElement>().Where(element => element.Name == "dropBox");

    // A table file of the server pack as a document; null when the pack has no such file.
    private static XmlDocument? Document(M2dReader reader, string file) {
        PackFileEntry? entry = reader.Files.FirstOrDefault(e => e.Name.EndsWith(file));
        if (entry == null) {
            return null;
        }
        var document = new XmlDocument();
        document.LoadXml(reader.GetString(entry));
        return document;
    }

    // A group's rows for the metadata. The parser keeps one row per item of a group (the last; ResolveFeatureLocale by
    // itemID), which is right for the server's own rows that a locale or feature row overrides. A box the client's rows
    // built (ClientDropRolls.Counts.ClientBoxIds) has no locale or feature rows, and an item its group lists twice is
    // two rows, each with its own weight, so it takes every row.
    public static IEnumerable<IndividualItemDrop.Group.Item> Rows(IndividualItemDrop.Group group, bool clientRows) => clientRows ? group.__v : group.v;

    public static IEnumerable<(int Id, IndividualItemDrop Box)> Read(XmlReader xml) {
        var root = (IndividualItemDropRoot) Serializer.Deserialize(xml)!;
        foreach (IndividualItemDrop box in root.dropBox) {
            yield return (box.dropBoxID, box);
        }
    }
}
