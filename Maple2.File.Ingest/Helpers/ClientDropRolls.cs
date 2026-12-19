using System.Xml;
using ClientTables = Ms2.Formats.Tables;

namespace Maple2.File.Ingest.Helpers;

// What a drop box holds and what each row gives come from the played client's table/individualitemdrop_final.xml,
// read as ItemDropTable::LoadIndividualBoxes reads it (ClientTables.IndividualDropBoxTable): the client lists the box's
// groups, items, counts, rank, enchant level, socket data, second item, tooltip and tradable and gacha flags. Its copy
// has no roll columns (weight, properJobWeight, imProperJobWeight, dropCount, dropCountProbability, grade,
// gradeProbability, smartDropRate as a percent, dropGroupMinLevel, serverDrop, isApplySmartGenderDrop, isAnnounce,
// isBindCharacter, disableBreak, constraintsQuest, mapDependency, rePackingLimitCountDeduction, assistBonus); those
// come from one server group of the box (Pick): the group of the same dropGroupID in the server pack's original KMS
// table (ServerDropTable.OriginalFile), else the same id in today's table, else the first group of the box no other
// client group took (original, then today's); each only when it is available and its available rows hold every item
// of the client group. A client row takes the server row of its item (the n-th row of an item the n-th, else the
// last), and every client row stays a row of its own: an item a group lists twice gives two rows, each with its own
// weight (ServerDropTable.Rows).
// A box is switched only when every client group has such a server group; otherwise it stays as before
// (ClientDropBoxes) and is counted as having no retail roll data: no rate is made up. A box whose client groups repeat
// a group id stays as before too, as the server keys a box's groups by id.
// A switched box replaces the server table's box of its id (or is added when the server table has none), so the
// server's rows the client does not list (today's table has later items in many monster boxes) are no longer dropped.
public static class ClientDropRolls {
    // NoRollData counts the kept boxes; TakenOnly those of them in which every client group has a server group with its
    // items, but for some only groups other client groups took. OtherGroupId: switched client groups whose rolls come
    // from a server group of another id. ClientBoxIds: the switched and added boxes.
    public sealed record Counts(int Switched, int Added, int NoRollData, int RepeatedGroupIds, int GroupsFromOriginal, int GroupsFromToday,
        int GroupsWithoutRolls, int TakenOnly, int OtherGroupId, IReadOnlySet<int> ClientBoxIds);

    // One diff line: the box, the group ("" for the box line), what happened and the box or group before and after.
    public sealed record Line(int BoxId, string GroupId, string Change, string Before, string After);

    // The row columns the client's row gives; every other column of the server's row is a roll column.
    private static readonly HashSet<string> RowResult = ["itemID", "itemID2", "minCount", "maxCount", "uiItemRank", "enchantLevel", "socketDataID",
        "showTooltip", "tradableCountDeduction", "showIconOnGachaUI"];
    private static readonly HashSet<string> NotCopied = ["locale", "feature"];

    private sealed record Source(string Table, XmlElement Group, List<XmlElement> Rows);

    public static Counts Switch(XmlDocument server, XmlDocument? original, XmlDocument? today, ClientTables.IndividualDropBoxTable.Result client,
            Func<XmlElement, bool> available, List<Line>? lines = null) {
        XmlElement root = server.DocumentElement!;
        Dictionary<string, List<XmlElement>> serverBoxes = Boxes(server);
        Dictionary<string, List<XmlElement>> originalBoxes = original == null ? [] : Boxes(original);
        Dictionary<string, List<XmlElement>> todayBoxes = today == null ? [] : Boxes(today);

        int switched = 0, added = 0, noRollData = 0, repeated = 0, fromOriginal = 0, fromToday = 0, withoutRolls = 0, takenOnly = 0, otherId = 0;
        var clientBoxIds = new HashSet<int>();
        foreach ((int id, ClientTables.IndividualDropBoxTable.Box box) in client.Boxes) {
            string boxId = id.ToString();
            serverBoxes.TryGetValue(boxId, out List<XmlElement>? current);
            string before = current == null ? "" : Summary(current.SelectMany(element => Children(element, "group")), available);
            if (box.Groups.Select(group => group.DropGroupId).Distinct().Count() < box.Groups.Count) {
                repeated++;
                lines?.Add(new Line(id, "", "kept: repeated group id", before, ""));
                continue;
            }
            List<Source?> sources = Pick(box, Groups(originalBoxes, "original", boxId, available), Groups(todayBoxes, "today", boxId, available),
                out HashSet<int> taken);
            if (sources.Any(source => source == null)) {
                noRollData++;
                bool onlyTaken = taken.Count == sources.Count(source => source == null);
                if (onlyTaken) {
                    takenOnly++;
                }
                lines?.Add(new Line(id, "", onlyTaken ? "kept: only groups other client groups took hold the items" : "kept: no retail roll data", before, ""));
                for (int i = 0; i < box.Groups.Count; i++) {
                    if (sources[i] == null) {
                        withoutRolls++;
                        lines?.Add(new Line(id, box.Groups[i].DropGroupId.ToString(), taken.Contains(i) ? "only taken groups hold the items" : "no retail roll data",
                            "", Items(box.Groups[i])));
                    }
                }
                continue;
            }

            // The box's own columns (its comment) stay the server's.
            XmlElement newBox = server.CreateElement("dropBox");
            XmlElement? boxColumns = current?[0] ?? (originalBoxes.TryGetValue(boxId, out List<XmlElement>? originalBox) ? originalBox[0] : null);
            foreach (XmlAttribute attribute in boxColumns?.Attributes.OfType<XmlAttribute>() ?? []) {
                if (!NotCopied.Contains(attribute.Name)) {
                    newBox.SetAttribute(attribute.Name, attribute.Value);
                }
            }
            newBox.SetAttribute("dropBoxID", boxId);
            for (int i = 0; i < box.Groups.Count; i++) {
                Source source = sources[i]!;
                if (source.Table == "original") {
                    fromOriginal++;
                } else {
                    fromToday++;
                }
                string sourceId = source.Group.GetAttribute("dropGroupID");
                if (sourceId != box.Groups[i].DropGroupId.ToString()) {
                    otherId++;
                }
                XmlElement group = Group(server, box.Groups[i], source);
                newBox.AppendChild(group);
                lines?.Add(new Line(id, box.Groups[i].DropGroupId.ToString(), $"rolls from {source.Table} group {sourceId}", "", Summary([group], _ => true)));
            }
            if (current == null) {
                root.AppendChild(newBox);
                added++;
            } else {
                root.InsertBefore(newBox, current[0]);
                foreach (XmlElement old in current) {
                    root.RemoveChild(old);
                }
                switched++;
            }
            clientBoxIds.Add(id);
            lines?.Add(new Line(id, "", current == null ? "added" : "switched", before, Summary(Children(newBox, "group"), _ => true)));
        }
        return new Counts(switched, added, noRollData, repeated, fromOriginal, fromToday, withoutRolls, takenOnly, otherId, clientBoxIds);
    }

    // The server group each client group takes its rolls from (null: none), in two passes so that no earlier client
    // group can take a group of the same id first:
    // 1. the group of the same dropGroupID in the original table, else the one of the same id in today's table;
    // 2. for a client group with neither, the first group of the box (original, then today's) no client group took.
    // A candidate must be available, and its available rows must hold every item of the client group.
    // Today's group of the same id comes before an original group of another id: the id is the slot the server keys,
    // and a box's groups of other ids often hold the same items with other rolls (a 5% bonus group beside a guaranteed
    // one, as in box 24001308, or a 50% copy of a 100% group), so a group of another id is taken only when neither
    // table has the same id with the items. No server group is taken twice; the same id in the other table is another
    // group. taken: the client groups left without a source only because every group with their items was taken.
    private static List<Source?> Pick(ClientTables.IndividualDropBoxTable.Box box, List<Source> original, List<Source> today, out HashSet<int> taken) {
        var sources = new Source?[box.Groups.Count];
        var used = new HashSet<XmlElement>();
        List<Source> all = [.. original, .. today];
        for (int i = 0; i < box.Groups.Count; i++) {
            ClientTables.IndividualDropBoxTable.Group group = box.Groups[i];
            string groupId = group.DropGroupId.ToString();
            sources[i] = all.FirstOrDefault(source => source.Group.GetAttribute("dropGroupID") == groupId && Holds(source, group));
            if (sources[i] is { } source) {
                used.Add(source.Group);
            }
        }
        taken = [];
        for (int i = 0; i < box.Groups.Count; i++) {
            if (sources[i] != null) {
                continue;
            }
            List<Source> holding = all.Where(source => Holds(source, box.Groups[i])).ToList();
            sources[i] = holding.FirstOrDefault(source => !used.Contains(source.Group));
            if (sources[i] is { } source) {
                used.Add(source.Group);
            } else if (holding.Count > 0) {
                taken.Add(i);
            }
        }
        return [.. sources];
    }

    // The box's available server groups that have available rows, in table order.
    private static List<Source> Groups(Dictionary<string, List<XmlElement>> boxes, string table, string boxId, Func<XmlElement, bool> available) {
        if (!boxes.TryGetValue(boxId, out List<XmlElement>? found)) {
            return [];
        }
        return found.SelectMany(box => Children(box, "group")).Where(available)
            .Select(group => new Source(table, group, Children(group, "v").Where(available).ToList()))
            .Where(source => source.Rows.Count > 0)
            .ToList();
    }

    private static bool Holds(Source source, ClientTables.IndividualDropBoxTable.Group group) {
        var items = source.Rows.Select(row => row.GetAttribute("itemID")).ToHashSet();
        return group.Rows.All(row => items.Contains(row.ItemId.ToString()));
    }

    // The client's group with the server group's roll columns.
    private static XmlElement Group(XmlDocument document, ClientTables.IndividualDropBoxTable.Group clientGroup, Source source) {
        XmlElement group = document.CreateElement("group");
        foreach (XmlAttribute attribute in source.Group.Attributes) {
            if (!NotCopied.Contains(attribute.Name) && attribute.Name != "dropGroupID") {
                group.SetAttribute(attribute.Name, attribute.Value);
            }
        }
        group.SetAttribute("dropGroupID", clientGroup.DropGroupId.ToString());
        var seen = new Dictionary<uint, int>();
        foreach (ClientTables.IndividualDropBoxTable.Row clientRow in clientGroup.Rows) {
            int n = seen.GetValueOrDefault(clientRow.ItemId);
            seen[clientRow.ItemId] = n + 1;
            List<XmlElement> same = source.Rows.Where(row => row.GetAttribute("itemID") == clientRow.ItemId.ToString()).ToList();
            XmlElement serverRow = same[Math.Min(n, same.Count - 1)];
            XmlElement row = document.CreateElement("v");
            foreach (XmlAttribute attribute in serverRow.Attributes) {
                if (!NotCopied.Contains(attribute.Name) && !RowResult.Contains(attribute.Name)) {
                    row.SetAttribute(attribute.Name, attribute.Value);
                }
            }
            Result(row, clientRow);
            group.AppendChild(row);
        }
        return group;
    }

    // The client row's result columns as its loader read them; a column the row does not write is left out (the
    // server's reader then takes its own default, as for a server row without it), the counts always written.
    private static void Result(XmlElement row, ClientTables.IndividualDropBoxTable.Row r) {
        bool Wrote(string name) => r.Attributes.Contains(name);
        row.SetAttribute("itemID", r.ItemId.ToString());
        if (Wrote("itemID2")) row.SetAttribute("itemID2", r.ItemId2.ToString());
        row.SetAttribute("minCount", r.MinCount.ToString());
        row.SetAttribute("maxCount", r.MaxCount.ToString());
        if (Wrote("uiItemRank")) row.SetAttribute("uiItemRank", r.UiItemRank.ToString());
        if (Wrote("enchantLevel")) row.SetAttribute("enchantLevel", r.EnchantLevel.ToString());
        if (Wrote("socketDataID")) row.SetAttribute("socketDataID", r.SocketDataId.ToString());
        if (Wrote("showTooltip")) row.SetAttribute("showTooltip", r.ShowTooltip.ToString());
        if (Wrote("tradableCountDeduction")) row.SetAttribute("tradableCountDeduction", r.TradableCountDeduction ? "1" : "0");
        if (Wrote("showIconOnGachaUI")) row.SetAttribute("showIconOnGachaUI", r.ShowIconOnGachaUI ? "1" : "0");
    }

    private static Dictionary<string, List<XmlElement>> Boxes(XmlDocument document) {
        var boxes = new Dictionary<string, List<XmlElement>>();
        foreach (XmlElement box in Children(document.DocumentElement!, "dropBox")) {
            string id = box.GetAttribute("dropBoxID");
            if (!boxes.TryGetValue(id, out List<XmlElement>? list)) {
                boxes[id] = list = [];
            }
            list.Add(box);
        }
        return boxes;
    }

    private static IEnumerable<XmlElement> Children(XmlElement parent, string name) =>
        parent.ChildNodes.OfType<XmlElement>().Where(element => element.Name == name);

    // "group:rows/weight-sum" per available group with rows, for the diff.
    private static string Summary(IEnumerable<XmlElement> groups, Func<XmlElement, bool> available) {
        return string.Join(" ", groups.Where(available).Select(group => {
            List<XmlElement> rows = Children(group, "v").Where(available).ToList();
            return rows.Count == 0 ? null : $"{group.GetAttribute("dropGroupID")}:{rows.Count}r/w{rows.Sum(row => long.TryParse(row.GetAttribute("weight"), out long w) ? w : 1)}";
        }).Where(text => text != null));
    }

    private static string Items(ClientTables.IndividualDropBoxTable.Group group) =>
        string.Join(",", group.Rows.Select(row => row.ItemId).Take(8)) + (group.Rows.Count > 8 ? $",+{group.Rows.Count - 8}" : "");
}
