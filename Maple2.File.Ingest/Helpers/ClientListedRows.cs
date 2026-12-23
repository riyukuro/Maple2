using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Serialization;
using M2dXmlGenerator;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.Parser.Tools;

namespace Maple2.File.Ingest.Helpers;

// A table/<region>/ file follows the data pack (PackTables), while its rows are filtered for LOCALE. The NA pack tags
// most rows of some tables locale="NA" with no row for KR, so under LOCALE=KR the filter keeps no row of those ids
// (dungeonroom.xml: 6 of 101 rooms, none between level 10 and 30; chapterbook.xml: 0 of 27). The played KR client's own
// copy of the table lists the ids it offers. A row id the filter leaves without a row is kept when that client lists
// the id in a row that is available for LOCALE: the pack's row for its own region, with each attribute the client row
// sets taken from the client row (chosen here: where the two differ, the client's value, as the player sees it), and
// the attributes only the pack's row has kept as they are. Ids the client does not list stay dropped. A kept row (the
// pack has one for the locale) takes the client row's values too, where the client row sets the field; an id only the
// client lists is added from the client row alone.
public static class ClientListedRows {
    // Changed: "id.attribute before->after" for each value a kept row took from the client.
    public sealed record Counts(int Ids, int Kept, int Added, int Dropped, IReadOnlyList<string> AddedIds, IReadOnlyList<string> PackValues,
        IReadOnlyList<string> Changed, IReadOnlyList<string> ClientOnlyIds);

    // The played client's copy of a region table: table/<locale>/<name> when it has one, else table/<name>.
    public static XmlDocument? PlayedTable(M2dReader? playedReader, string locale, string name) {
        if (playedReader == null) {
            return null;
        }
        string regional = $"table/{locale.ToLowerInvariant()}/{name}";
        PackFileEntry? entry = playedReader.Files.FirstOrDefault(file => file.Name == regional)
                               ?? playedReader.Files.FirstOrDefault(file => file.Name == $"table/{name}");
        return entry == null ? null : playedReader.GetXmlDocument(entry);
    }

    // As above, its text cleaned up as the parser cleans up the pack's (sanitize), so both copies read alike.
    public static XmlDocument? PlayedTable(M2dReader? playedReader, string locale, string name, Func<string, string> sanitize) {
        XmlDocument? played = PlayedTable(playedReader, locale, name);
        if (played == null) {
            return null;
        }
        var doc = new XmlDocument();
        doc.LoadXml(sanitize(played.OuterXml));
        return doc;
    }

    // The played client's copy for LOCALE over the pack's region, or none when the two are the same region.
    public static XmlDocument? PlayedTableForLocale(M2dReader? playedReader, string name, Func<string, string> sanitize) {
        return string.Equals(FeatureLocaleFilter.Locale, PackTables.Locale, StringComparison.OrdinalIgnoreCase)
            ? null
            : PlayedTable(playedReader, FeatureLocaleFilter.Locale, name, sanitize);
    }

    // The data pack's table/<pack region>/<name> (else table/<name>) with the client-listed rows added, read with the
    // parser's root type T; rows come back as the parser's filter resolves them. The read is the parser's own
    // (parser 2.3.7: ParseChapterBook first drops empty attributes, Sanitizer.RemoveEmpty; ParseDungeonRoom does not).
    public static T Read<T>(M2dReader xmlReader, M2dReader? playedReader, string name, string rowTag, string key, bool removeEmpty, out Counts? counts) where T : class {
        return Read<T>(xmlReader, playedReader, name, rowTag, key, removeEmpty ? Sanitizer.RemoveEmpty : xml => xml, out counts);
    }

    // As above, with the parser's own clean-up of the pack's text (sanitize: what its Parse method runs before reading).
    public static T Read<T>(M2dReader xmlReader, M2dReader? playedReader, string name, string rowTag, string key, Func<string, string> sanitize, out Counts? counts) where T : class {
        XmlDocument? client = PlayedTableForLocale(playedReader, name, sanitize);
        return Read<T>(xmlReader.GetString(PackEntry(xmlReader, name)), client, rowTag, key, sanitize, PackTables.Locale, out counts);
    }

    // The data pack's table/<pack region>/<name>, else its table/<name>.
    public static PackFileEntry PackEntry(M2dReader xmlReader, string name) {
        string regional = $"table/{PackTables.Locale.ToLowerInvariant()}/{name}";
        return xmlReader.Files.FirstOrDefault(file => file.Name == regional)
               ?? xmlReader.Files.First(file => file.Name == $"table/{name}");
    }

    // The pack's text of a table, cleaned up as the parser does, with the client document's listed rows added (Add, for
    // LOCALE over the pack's region packLocale); no client document reads the pack's rows alone.
    public static T Read<T>(string packXml, XmlDocument? client, string rowTag, string key, Func<string, string> sanitize, string packLocale, out Counts? counts) where T : class {
        var serializer = new XmlSerializer(typeof(T));
        var server = new XmlDocument();
        server.LoadXml(sanitize(packXml));
        counts = null;
        if (client != null) {
            counts = Add(server, client, rowTag, key, FeatureLocaleFilter.Locale, packLocale, Available, RowReads(serializer), RowReading(serializer));
        }
        using var reader = new XmlNodeReader(server);
        return (T) serializer.Deserialize(reader)!;
    }

    public static bool Available(XmlElement row) => FeatureLocaleFilter.FeatureEnabled(row.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(row.GetAttribute("locale"));

    // Whether a row alone reads with the root's serializer (an attribute value the parser cannot read throws).
    public static Func<XmlElement, bool> RowReads(XmlSerializer serializer) => row => Parses(serializer, row);

    // What the parser reads from a row alone, written back out (null when it cannot read it): two rows that read the same
    // values read alike, however their text is written (400 or 400.0, a default left out or written).
    public static Func<XmlElement, string?> RowReading(XmlSerializer serializer) => row => {
        try {
            var doc = new XmlDocument();
            doc.LoadXml("<ms2>" + row.OuterXml + "</ms2>");
            using var reader = new XmlNodeReader(doc);
            object read = serializer.Deserialize(reader)!;
            using var writer = new StringWriter(CultureInfo.InvariantCulture);
            serializer.Serialize(writer, read);
            // -0 reads as 0 (a direction written -0,1,0 points the same way as 0,1,0).
            return NegativeZero.Replace(writer.ToString(), "${zero}");
        } catch (InvalidOperationException) {
            return null;
        }
    };

    private static readonly Regex NegativeZero = new(@"(?<![\w.])-(?<zero>0(?:\.0+)?)(?![\w.])", RegexOptions.Compiled);

    // A numeric id reads as its number (the NA pack writes some ids with leading zeros: magicpath.xml 00400001, which
    // the client lists as 400001).
    private static string KeyOf(string raw) =>
        long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long id) ? id.ToString(CultureInfo.InvariantCulture) : raw;

    private static bool Parses(XmlSerializer serializer, XmlElement row) {
        try {
            var doc = new XmlDocument();
            doc.LoadXml("<ms2>" + row.OuterXml + "</ms2>");
            using var reader = new XmlNodeReader(doc);
            serializer.Deserialize(reader);
            return true;
        } catch (InvalidOperationException) {
            return false;
        }
    }

    // Adds to the server document's root one row for each id that has no available row while the client document
    // lists it in an available row. The added row is the last row of the id tagged with the pack's region, with the
    // client row's attributes over it (its feature too, or none when the client row has none), locale set to the
    // locale, and the client row's child elements in place of its own when the client row has any; with no row for the
    // pack's region, from the client row alone. A client value
    // the parser cannot read (parses false) is left at the pack's value and named in PackValues. A kept id's available
    // rows take the client's values the same way, row for row by feature and locale (the client row's feature and
    // locale aside, so the filter's pick stays). An id
    // with no row in the pack at all is added from the client row alone, its unreadable values left out. Ids match by
    // number when numeric. reading (when given): a kept row counts as changed only where what the parser reads of it
    // changed, not where only the text differs.
    public static Counts Add(XmlDocument server, XmlDocument client, string rowTag, string key, string locale, string packLocale,
            Func<XmlElement, bool> available, Func<XmlElement, bool> parses, Func<XmlElement, string?>? reading = null) {
        XmlElement root = server.DocumentElement!;
        var groups = new Dictionary<string, List<XmlElement>>();
        foreach (XmlElement row in root.ChildNodes.OfType<XmlElement>().Where(row => row.Name == rowTag)) {
            string id = KeyOf(row.GetAttribute(key));
            if (!groups.TryGetValue(id, out List<XmlElement>? rows)) {
                groups[id] = rows = [];
            }
            rows.Add(row);
        }
        var listed = new Dictionary<string, XmlElement>();
        var listedRows = new Dictionary<string, List<XmlElement>>();
        foreach (XmlElement row in client.DocumentElement!.ChildNodes.OfType<XmlElement>().Where(row => row.Name == rowTag && available(row))) {
            string id = KeyOf(row.GetAttribute(key));
            listed[id] = row;
            if (!listedRows.TryGetValue(id, out List<XmlElement>? rows)) {
                listedRows[id] = rows = [];
            }
            rows.Add(row);
        }

        int kept = 0;
        var added = new List<string>();
        var packValues = new List<string>();
        var changed = new List<string>();
        foreach ((string id, List<XmlElement> rows) in groups) {
            if (rows.Any(available)) {
                kept++;
                if (listed.TryGetValue(id, out XmlElement? listedRow)) {
                    // Row for row: the n-th pack row of a feature and locale takes the n-th client row of the same feature
                    // and locale (else that pair's last, else the client's last row of the id), so feature twins stay
                    // twins and the filter's pick reads the client's values for the same pick.
                    // The last pack row of a pair takes the pair's last client row: of an id listed twice the client
                    // keeps the last.
                    List<XmlElement> availableRows = rows.Where(available).ToList();
                    var seen = new Dictionary<string, int>();
                    foreach (XmlElement row in availableRows) {
                        string variant = Variant(row);
                        int n = seen.GetValueOrDefault(variant);
                        seen[variant] = n + 1;
                        List<XmlElement> same = listedRows[id].Where(clientRow => Variant(clientRow) == variant).ToList();
                        bool lastOfPair = n == availableRows.Count(other => Variant(other) == variant) - 1;
                        XmlElement source = same.Count == 0 ? listedRow : same[lastOfPair ? same.Count - 1 : Math.Min(n, same.Count - 1)];
                        Overlay(row, source, id, false, parses, reading, packValues, changed);
                    }
                }
                continue;
            }
            if (!listed.TryGetValue(id, out XmlElement? clientRow)) {
                continue;
            }
            XmlElement? pack = rows.LastOrDefault(row => string.Equals(row.GetAttribute("locale"), packLocale, StringComparison.OrdinalIgnoreCase));
            XmlElement? merged;
            if (pack == null) {
                // The pack has the id for other regions only: from the client row alone, as an id only the client has.
                merged = FromClient(server, clientRow, rowTag, key, id, locale, available, parses, packValues);
            } else {
                merged = (XmlElement) pack.CloneNode(true);
                merged.RemoveAttribute("feature");
                merged.SetAttribute("locale", locale);
                Overlay(merged, clientRow, id, true, parses, null, packValues, null);
                if (!available(merged) || !parses(merged)) {
                    merged = null;
                }
            }
            if (merged == null) {
                continue;
            }
            root.AppendChild(merged);
            added.Add(id);
        }
        var clientOnly = new List<string>();
        foreach ((string id, XmlElement clientRow) in listed) {
            if (groups.ContainsKey(id)) {
                continue;
            }
            XmlElement? row = FromClient(server, clientRow, rowTag, key, id, locale, available, parses, packValues);
            if (row == null) {
                continue;
            }
            root.AppendChild(row);
            clientOnly.Add(id);
        }
        return new Counts(groups.Count, kept, added.Count, groups.Count - kept - added.Count, added, packValues, changed, clientOnly);
    }

    // A row made from the client row alone, its unreadable values left out (null when it is not available or cannot be read).
    private static XmlElement? FromClient(XmlDocument server, XmlElement clientRow, string rowTag, string key, string id, string locale,
            Func<XmlElement, bool> available, Func<XmlElement, bool> parses, List<string> packValues) {
        XmlElement row = server.CreateElement(rowTag);
        row.SetAttribute(key, id);
        row.SetAttribute("locale", locale);
        Overlay(row, clientRow, id, true, parses, null, packValues, null);
        return available(row) && parses(row) ? row : null;
    }

    private static string Variant(XmlElement row) =>
        row.GetAttribute("feature") + "|" + row.GetAttribute("locale").ToUpperInvariant();

    // Puts the client row's child elements (when it has any) and each attribute it sets over the row; a value the
    // parser cannot read keeps the row's own and is named in packValues. withFeature: the client's feature as well.
    // changed (when given) names each value that changed, by what reading gives when given, else by the text.
    private static void Overlay(XmlElement row, XmlElement clientRow, string id, bool withFeature, Func<XmlElement, bool> parses,
            Func<XmlElement, string?>? reading, List<string> packValues, List<string>? changed) {
        string? read = changed != null ? reading?.Invoke(row) : null;
        // Whether what the row reads changed since the last check (by its text when no reading is given).
        bool ReadChanged(string? textBefore, string? textAfter) {
            if (reading == null) {
                return textBefore != textAfter;
            }
            string? now = reading(row);
            bool differs = now != read;
            read = now;
            return differs;
        }
        if (clientRow.ChildNodes.OfType<XmlElement>().Any()) {
            string beforeChildren = string.Concat(row.ChildNodes.OfType<XmlElement>().Select(child => child.OuterXml));
            foreach (XmlElement child in row.ChildNodes.OfType<XmlElement>().ToList()) {
                row.RemoveChild(child);
            }
            foreach (XmlElement child in clientRow.ChildNodes.OfType<XmlElement>()) {
                row.AppendChild(row.OwnerDocument.ImportNode(child, true));
            }
            if (changed != null && ReadChanged(beforeChildren, string.Concat(row.ChildNodes.OfType<XmlElement>().Select(child => child.OuterXml)))) {
                changed.Add($"{id}.<children>");
            }
        }
        foreach (XmlAttribute attribute in clientRow.Attributes) {
            // An empty value is no value (the parser's reads drop it or cannot read it).
            if (attribute.Name == "locale" || (!withFeature && attribute.Name == "feature") || attribute.Value.Length == 0) {
                continue;
            }
            string? before = row.HasAttribute(attribute.Name) ? row.GetAttribute(attribute.Name) : null;
            if (before == attribute.Value) {
                continue;
            }
            row.SetAttribute(attribute.Name, attribute.Value);
            if (parses(row)) {
                if (changed != null && ReadChanged(before, attribute.Value)) {
                    changed.Add($"{id}.{attribute.Name} {before ?? "none"}->{attribute.Value}");
                }
                continue;
            }
            if (before == null) {
                row.RemoveAttribute(attribute.Name);
            } else {
                row.SetAttribute(attribute.Name, before);
            }
            packValues.Add($"{id}.{attribute.Name}");
        }
    }
}
