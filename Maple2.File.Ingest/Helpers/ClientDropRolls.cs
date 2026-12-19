using System.Xml;
using ClientTables = Ms2.Formats.Tables;

namespace Maple2.File.Ingest.Helpers;

// What a drop box holds and what each row gives come from the played client's table/individualitemdrop_final.xml,
// read as ItemDropTable::LoadIndividualBoxes reads it (ClientTables.IndividualDropBoxTable): the client lists the box's
// groups, items, counts, rank, enchant level, socket data, second item, tooltip and tradable and gacha flags. Its copy
// has no roll columns (weight, properJobWeight, imProperJobWeight, dropCount, dropCountProbability, grade,
// gradeProbability, smartDropRate as a percent, dropGroupMinLevel, serverDrop, isApplySmartGenderDrop, isAnnounce,
// isBindCharacter, disableBreak, constraintsQuest, mapDependency, rePackingLimitCountDeduction, assistBonus); those
// come from the server pack's original KMS table (ServerDropTable.OriginalFile) and, for a group it does not have,
// from today's table: the first available server group of the box whose available rows hold every item of the client
// group. A client row takes the server row of its item (the n-th row of an item the n-th, else the last).
// A box is switched only when every client group has such a server group; otherwise it stays as before
// (ClientDropBoxes) and is counted as having no retail roll data: no rate is made up. A box whose client groups repeat
// a group id stays as before too, as the server keys a box's groups by id.
// A switched box replaces the server table's box of its id (or is added when the server table has none), so the
// server's rows the client does not list (today's table has later items in many monster boxes) are no longer dropped.
// The server's table reader keeps one row per item of a group (the last), so of a client group that lists an item twice
// the last row stays.
public static class ClientDropRolls {
    public sealed record Counts(int Switched, int Added, int NoRollData, int RepeatedGroupIds, int GroupsFromOriginal, int GroupsFromToday,
        int GroupsWithoutRolls);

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

        int switched = 0, added = 0, noRollData = 0, repeated = 0, fromOriginal = 0, fromToday = 0, withoutRolls = 0;
        foreach ((int id, ClientTables.IndividualDropBoxTable.Box box) in client.Boxes) {
            string boxId = id.ToString();
            serverBoxes.TryGetValue(boxId, out List<XmlElement>? current);
            string before = current == null ? "" : Summary(current.SelectMany(element => Children(element, "group")), available);
            if (box.Groups.Select(group => group.DropGroupId).Distinct().Count() < box.Groups.Count) {
                repeated++;
                lines?.Add(new Line(id, "", "kept: repeated group id", before, ""));
                continue;
            }
            var sources = new List<Source?>();
            foreach (ClientTables.IndividualDropBoxTable.Group group in box.Groups) {
                sources.Add(Find(originalBoxes, "original", boxId, group, available) ?? Find(todayBoxes, "today", boxId, group, available));
            }
            if (sources.Any(source => source == null)) {
                noRollData++;
                lines?.Add(new Line(id, "", "kept: no retail roll data", before, ""));
                for (int i = 0; i < box.Groups.Count; i++) {
                    if (sources[i] == null) {
                        withoutRolls++;
                        lines?.Add(new Line(id, box.Groups[i].DropGroupId.ToString(), "no retail roll data", "", Items(box.Groups[i])));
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
                XmlElement group = Group(server, box.Groups[i], source);
                newBox.AppendChild(group);
                lines?.Add(new Line(id, box.Groups[i].DropGroupId.ToString(), $"rolls from {source.Table} group {source.Group.GetAttribute("dropGroupID")}",
                    "", Summary([group], _ => true)));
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
            lines?.Add(new Line(id, "", current == null ? "added" : "switched", before, Summary(Children(newBox, "group"), _ => true)));
        }
        return new Counts(switched, added, noRollData, repeated, fromOriginal, fromToday, withoutRolls);
    }

    private static Source? Find(Dictionary<string, List<XmlElement>> boxes, string table, string boxId, ClientTables.IndividualDropBoxTable.Group group,
            Func<XmlElement, bool> available) {
        if (!boxes.TryGetValue(boxId, out List<XmlElement>? found)) {
            return null;
        }
        var items = group.Rows.Select(row => row.ItemId.ToString()).ToHashSet();
        foreach (XmlElement serverGroup in found.SelectMany(box => Children(box, "group")).Where(available)) {
            List<XmlElement> rows = Children(serverGroup, "v").Where(available).ToList();
            if (rows.Count > 0 && items.IsSubsetOf(rows.Select(row => row.GetAttribute("itemID")))) {
                return new Source(table, serverGroup, rows);
            }
        }
        return null;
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
