namespace Maple2.Model.Metadata;

// The items' names in the languages players use, besides the one the metadata was ingested in (ItemMetadata.Name): the
// name the played client shows first. A player types the name the client shows, so a search looks in all of them.
public record ItemNameTable(IReadOnlyDictionary<int, string[]> Names) : Table {
    public static readonly ItemNameTable Empty = new(new Dictionary<int, string[]>());

    // The item's name; when the metadata's language has none, the one the played client shows.
    public string NameOf(ItemMetadata item) =>
        !string.IsNullOrWhiteSpace(item.Name) ? item.Name : Names.TryGetValue(item.Id, out string[]? names) && names.Length > 0 ? names[0] : string.Empty;

    // The item with that name.
    public ItemMetadata Named(ItemMetadata item) => string.IsNullOrWhiteSpace(item.Name) && NameOf(item) is { Length: > 0 } name ? item with { Name = name } : item;

    // The text without its spaces, made once for a search: the names are compared without them, and a text of many
    // thousand spaces would be walked again for each letter of each name.
    public static string Letters(string text) => string.Concat(text.Where(letter => !char.IsWhiteSpace(letter)));

    // Whether one of the item's names holds the text (Letters), in any case and with or without its spaces.
    public bool HasText(ItemMetadata item, string text) {
        if (item.Name != null && Holds(item.Name, text)) {
            return true;
        }
        if (Names.TryGetValue(item.Id, out string[]? names)) {
            foreach (string name in names) {
                if (Holds(name, text)) {
                    return true;
                }
            }
        }
        return false;
    }

    // Letter by letter without a copy: a search asks this of every offer.
    public static bool Holds(string name, string text) {
        for (int start = 0; start < name.Length; start++) {
            if (start > 0 && char.IsWhiteSpace(name[start])) {
                continue;
            }
            if (HoldsAt(name, start, text)) {
                return true;
            }
        }
        return string.IsNullOrWhiteSpace(text);
    }

    private static bool HoldsAt(string name, int at, string text) {
        foreach (char letter in text) {
            if (char.IsWhiteSpace(letter)) {
                continue;
            }
            while (at < name.Length && char.IsWhiteSpace(name[at])) {
                at++;
            }
            if (at == name.Length || char.ToUpperInvariant(name[at]) != char.ToUpperInvariant(letter)) {
                return false;
            }
            at++;
        }
        return true;
    }

    // The table of several lists of names in order, without the names the metadata has itself (known) and those that
    // differ only in case or spaces.
    public static ItemNameTable Of(IReadOnlyDictionary<int, string> known, IEnumerable<IReadOnlyDictionary<int, string>> lists) {
        var names = new Dictionary<int, List<string>>();
        foreach (IReadOnlyDictionary<int, string> list in lists) {
            foreach ((int id, string name) in list) {
                if (string.IsNullOrWhiteSpace(name) || (known.TryGetValue(id, out string? own) && Same(own, name))) {
                    continue;
                }
                if (!names.TryGetValue(id, out List<string>? others)) {
                    names[id] = others = [];
                }
                if (!others.Any(other => Same(other, name))) {
                    others.Add(name);
                }
            }
        }
        return names.Count == 0 ? Empty : new ItemNameTable(names.ToDictionary(entry => entry.Key, entry => entry.Value.ToArray()));
    }

    private static bool Same(string? first, string second) => first != null && Holds(first, second) && Holds(second, first);
}
