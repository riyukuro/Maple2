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
    // has no available row for are taken from the client's copy (ClientDropBoxes). counts and rolls are null without
    // a client table.
    public static IEnumerable<(int Id, IndividualItemDrop Box)> Read(M2dReader reader, string file, XmlDocument? client, out ClientDropBoxes.Counts? counts,
            Func<string, bool>? itemBox = null, ClientTables.IndividualDropBoxTable.Result? clientBoxes = null) {
        return Read(reader, file, client, out counts, out ClientDropRolls.Counts? _, itemBox, clientBoxes);
    }

    public static IEnumerable<(int Id, IndividualItemDrop Box)> Read(M2dReader reader, string file, XmlDocument? client, out ClientDropBoxes.Counts? counts,
            out ClientDropRolls.Counts? rolls, Func<string, bool>? itemBox = null, ClientTables.IndividualDropBoxTable.Result? clientBoxes = null,
            List<ClientDropRolls.Line>? lines = null) {
        counts = null;
        rolls = null;
        if (client == null) {
            return Read(reader, file);
        }
        XmlDocument server = Document(reader, file) ?? throw new FileNotFoundException($"The server pack has no {file}");
        if (clientBoxes != null) {
            rolls = ClientDropRolls.Switch(server, Document(reader, OriginalFile), Document(reader, TodayFile), clientBoxes, ClientListedRows.Available, lines);
        }
        counts = ClientDropBoxes.Add(server, client, ClientListedRows.Available, itemBox);
        return Read(new XmlNodeReader(server)).ToList();
    }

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
