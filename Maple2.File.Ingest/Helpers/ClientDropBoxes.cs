using System.Xml;

namespace Maple2.File.Ingest.Helpers;

// The server pack's drop table holds some KR boxes with NA or CN rows only, so under LOCALE=KR the filter leaves them
// empty: opening one gives nothing, and a select box lists nothing (the client builds its dialog from its own copy of
// the table, table/individualitemdrop_final.xml, ItemDropTable). The played client's copy has KR rows for many of
// them. A box with no available row in the server's table is taken from the client's copy when the client has
// available rows for it.
// A box an item use opens (itemBox, ItemBoxDropIds) that the client lists holds what the client's box dialog and
// tooltip show: the same groups with the same items, compared per group by item set (the group ids differ between the
// tables: the server's KR group 3 of the adventure bonus box 330001968 is the client's group 2). The server box in
// place stays when it holds them; else the first other server table (bases: the original KMS table, then today's)
// whose box holds them takes its place, with its rates; else the box becomes the client's groups, with nothing of the
// server's groups added (no union: Prestige Reward Box 330002623 shows 7 rewards, not the 12 of an older version).
// A monster or other field box keeps only its server rows: the client's rows carry no drop chances, so its groups
// would drop on every kill.
//
// The client's rows have the item ids, counts, rank, enchant level, socket data and smart drop settings, but no
// weight, properJobWeight, imProperJobWeight, dropCount, dropCountProbability, grade, gradeProbability, isAnnounce,
// isBindCharacter, disableBreak, constraintsQuest, mapDependency, dropGroupMinLevel or serverDrop. A client group
// taken into a box takes those from a server group of the box (the box in place, then the bases' boxes) whose rows
// hold each of its items (each item id matched in order): the group of the same id first, else the first other group
// no earlier client group took (330001968's Colorful Crystal group keeps its 0.5% drop chance). Otherwise the client
// group is kept as it is: without weights a plain group gives one of its items at an equal chance and a smart drop
// group gives the player's job item; no rate is made up, and a group never mixes weighted and unweighted rows (a row
// of weight 0 beside weighted rows would never drop). The counts are always the client's, read as ItemDropTable reads
// them: minCount 1 when absent, maxCount at least minCount. The server's NA row may have other counts (Prestige Reward
// Box 330002623: Onyx Crystal 4800 on the server, 2550 in the client), and its maxCount must not turn the client's
// fixed count into a range.
public static class ClientDropBoxes {
    // Replaced: server boxes with no available row taken from the client's copy (Appended: boxes the server lacks).
    // ItemBoxesKept: item boxes the client lists whose box in place holds the client's groups; ItemBoxesFromBase: those
    // a base's box took the place of; ItemBoxesFromClient: those that became the client's groups. ServerGroups and
    // ClientGroups: the client groups taken with and without a server group's rolls.
    public sealed record Counts(int Replaced, int Appended, int ServerGroups, int ClientGroups, int ItemBoxesKept = 0, int ItemBoxesFromBase = 0,
        int ItemBoxesFromClient = 0);

    private static readonly HashSet<string> NotCopied = ["locale", "feature"];

    public static Counts Add(XmlDocument server, XmlDocument client, Func<XmlElement, bool> available, Func<string, bool>? itemBox = null,
            IReadOnlyList<XmlDocument>? bases = null) {
        XmlElement root = server.DocumentElement!;
        Dictionary<string, XmlElement> serverBoxes = FirstBoxes(server);
        List<Dictionary<string, XmlElement>> baseBoxes = (bases ?? []).Select(FirstBoxes).ToList();

        int replaced = 0, appended = 0, serverGroups = 0, clientGroups = 0, kept = 0, fromBase = 0, fromClient = 0;
        foreach (XmlElement clientBox in Children(client.DocumentElement!, "dropBox")) {
            int clientCount = GroupsWithRows(clientBox, available);
            if (clientCount == 0) {
                continue;
            }
            string boxId = clientBox.GetAttribute("dropBoxID");
            serverBoxes.TryGetValue(boxId, out XmlElement? serverBox);
            List<XmlElement> candidates = baseBoxes.Select(boxes => boxes.GetValueOrDefault(boxId)).OfType<XmlElement>().ToList();
            if (itemBox?.Invoke(boxId) == true) {
                List<string> wanted = ItemSets(clientBox, available);
                if (serverBox != null && ItemSets(serverBox, available).SequenceEqual(wanted)) {
                    kept++;
                    continue;
                }
                if (candidates.FirstOrDefault(box => ItemSets(box, available).SequenceEqual(wanted)) is { } match) {
                    var taken = (XmlElement) server.ImportNode(match, true);
                    if (serverBox != null) {
                        root.ReplaceChild(taken, serverBox);
                    } else {
                        root.AppendChild(taken);
                    }
                    serverBoxes[boxId] = taken;
                    fromBase++;
                    continue;
                }
                fromClient++;
            } else if (serverBox != null && GroupsWithRows(serverBox, available) > 0) {
                continue;
            }

            var box = (XmlElement) server.ImportNode(clientBox, true);
            ClientCounts(box);
            if (serverBox != null) {
                candidates.Insert(0, serverBox);
                CopyMissing(serverBox, box);
            }
            var used = new HashSet<XmlElement>();
            foreach (XmlElement group in Children(box, "group")) {
                if (!available(group)) {
                    continue;
                }
                if (TakeServerValues(candidates, group, available, used)) {
                    serverGroups++;
                } else {
                    clientGroups++;
                }
            }
            if (serverBox != null) {
                root.ReplaceChild(box, serverBox);
                serverBoxes[boxId] = box;
                replaced++;
            } else {
                root.AppendChild(box);
                serverBoxes[boxId] = box;
                appended++;
            }
        }
        return new Counts(replaced, appended, serverGroups, clientGroups, kept, fromBase, fromClient);
    }

    // The first box of each id (a table has each id once; ServerDropTable.OriginalBase checks the two server tables).
    private static Dictionary<string, XmlElement> FirstBoxes(XmlDocument document) {
        var boxes = new Dictionary<string, XmlElement>();
        foreach (XmlElement box in Children(document.DocumentElement!, "dropBox")) {
            boxes.TryAdd(box.GetAttribute("dropBoxID"), box);
        }
        return boxes;
    }

    // The box's available groups with available rows, each as its sorted item ids (itemID and a nonzero itemID2), sorted:
    // what the box dialog lists, apart from the group ids.
    private static List<string> ItemSets(XmlElement box, Func<XmlElement, bool> available) {
        if (!available(box)) {
            return [];
        }
        return Children(box, "group").Where(group => HasRows(group, available))
            .Select(group => string.Join(",", Children(group, "v").Where(available)
                .SelectMany(v => new[] { v.GetAttribute("itemID"), v.GetAttribute("itemID2") })
                .Where(id => id.Length > 0 && id != "0").Distinct().Order(StringComparer.Ordinal)))
            .Order(StringComparer.Ordinal).ToList();
    }

    // The box's available groups that have an available row (0 when the box itself is not available).
    private static int GroupsWithRows(XmlElement box, Func<XmlElement, bool> available) {
        return available(box) ? Children(box, "group").Count(group => HasRows(group, available)) : 0;
    }

    private static bool HasRows(XmlElement group, Func<XmlElement, bool> available) {
        return available(group) && Children(group, "v").Any(available);
    }

    // A server group of the candidate boxes whose rows hold each of the client group's available rows (the k-th row of
    // an item id with the k-th server row of that id): the group of the same id first, else the first other group not
    // used yet. Its attributes the client lacks are copied to the group and the rows.
    private static bool TakeServerValues(IReadOnlyList<XmlElement> boxes, XmlElement group, Func<XmlElement, bool> available, HashSet<XmlElement> used) {
        string groupId = group.GetAttribute("dropGroupID");
        List<XmlElement> clientRows = Children(group, "v").Where(available).ToList();
        List<XmlElement> serverGroups = boxes.SelectMany(box => Children(box, "group")).Where(g => !used.Contains(g)).ToList();
        foreach (XmlElement serverGroup in serverGroups.Where(g => g.GetAttribute("dropGroupID") == groupId)
                     .Concat(serverGroups.Where(g => g.GetAttribute("dropGroupID") != groupId))) {
            List<(XmlElement Client, XmlElement Server)>? pairs = Pairs(serverGroup, clientRows);
            if (pairs == null) {
                continue;
            }
            used.Add(serverGroup);
            CopyMissing(serverGroup, group);
            foreach ((XmlElement row, XmlElement match) in pairs) {
                CopyMissing(match, row);
            }
            return true;
        }
        return false;
    }

    private static List<(XmlElement Client, XmlElement Server)>? Pairs(XmlElement serverGroup, List<XmlElement> clientRows) {
        var serverRows = Children(serverGroup, "v").ToLookup(v => v.GetAttribute("itemID"));
        var seen = new Dictionary<string, int>();
        var pairs = new List<(XmlElement Client, XmlElement Server)>();
        foreach (XmlElement row in clientRows) {
            string itemId = row.GetAttribute("itemID");
            int k = seen.GetValueOrDefault(itemId);
            seen[itemId] = k + 1;
            XmlElement? match = serverRows[itemId].ElementAtOrDefault(k);
            if (match == null) {
                return null;
            }
            pairs.Add((row, match));
        }
        return pairs;
    }

    // Writes each row's counts as the client reads them (ItemDropTable row load), so CopyMissing takes none from the
    // server's row.
    private static void ClientCounts(XmlElement parent) {
        foreach (XmlElement row in parent.GetElementsByTagName("v").OfType<XmlElement>().ToList()) {
            int min = int.TryParse(row.GetAttribute("minCount"), out int value) ? value : 1;
            int max = int.TryParse(row.GetAttribute("maxCount"), out value) ? value : 0;
            row.SetAttribute("minCount", min.ToString());
            row.SetAttribute("maxCount", Math.Max(min, max).ToString());
        }
    }

    private static void CopyMissing(XmlElement from, XmlElement to) {
        foreach (XmlAttribute attribute in from.Attributes) {
            if (!NotCopied.Contains(attribute.Name) && !to.HasAttribute(attribute.Name)) {
                to.SetAttribute(attribute.Name, attribute.Value);
            }
        }
    }

    private static IEnumerable<XmlElement> Children(XmlElement parent, string name) {
        return parent.ChildNodes.OfType<XmlElement>().Where(child => child.Name == name).ToList();
    }
}
