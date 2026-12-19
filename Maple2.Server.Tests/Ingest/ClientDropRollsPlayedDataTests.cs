using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// Table cite for the drop boxes (ClientDropRolls): every box of the played client's table/individualitemdrop_final.xml
// (ItemDropTable::LoadIndividualBoxes, 0x1402ed0a0, itemdroptable.cpp:1530) whose groups each have a server group with
// their items holds the client's groups and rows, in order, every row (an item a group lists twice is two rows), with
// the client's counts and that server group's weights, smart drop rate and drop counts. The server group: the same
// dropGroupID in the original KMS table, else in today's, else the first group of the box no other client group took;
// a box with a client group that only a taken group holds is left as it was. The rows are read here with XmlDocument
// and the ingest's locale and feature test, apart from the reader under test; items the played client has no item data
// for are left out as the ingest leaves them out.
// Needs MS2_DATA_FOLDER and MS2_PLAYED_CLIENT_XML (PlayedClientData): Assert.Ignore without them.
[NonParallelizable]
public class ClientDropRollsPlayedDataTests {
    [Test]
    public void DropBoxes_HoldThePlayedClientsRowsWithTheServersRolls() {
        using PlayedClientData data = PlayedClientData.Open();
        string locale = data.Locale;
        M2dReader server = data.Server, played = data.Played;
        var mapper = new ServerTableMapper(server, data.Xml, played);
        var table = (IndividualDropItemTable) typeof(ServerTableMapper).GetMethod("ParseIndividualItemDropTable", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(mapper, null)!;
        XmlDocument client = ClientListedRows.PlayedTable(played, locale, "individualitemdrop_final.xml")!;
        XmlDocument original = Doc(server, "table/Server/individualItemDrop_Final_Backup.xml");
        XmlDocument today = Doc(server, "table/Server/individualItemDrop_Final.xml");
        HashSet<int> known = PlayedItemIndex.Of(played).Ids;
        Dictionary<string, List<XmlElement>> originalBoxes = Boxes(original), todayBoxes = Boxes(today);
        var wrong = new List<string>();
        int checkedBoxes = 0, checkedRows = 0, sameIdGroups = 0, repeatedRows = 0;
        var seen = new HashSet<string>();
        foreach (XmlElement box in Children(client.DocumentElement!, "dropBox")) {
            string id = box.GetAttribute("dropBoxID");
            if (!FeatureLocaleFilter.FeatureEnabled(box.GetAttribute("feature")) || !seen.Add(id)) {
                continue;
            }
            List<XmlElement> groups = Children(box, "group").Where(ClientListedRows.Available)
                .Where(group => Children(group, "v").Any(ClientListedRows.Available)).ToList();
            if (groups.Count == 0 || groups.Select(group => group.GetAttribute("dropGroupID")).Distinct().Count() < groups.Count) {
                continue;
            }
            List<(XmlElement Group, List<XmlElement> Rows)> candidates = [.. Groups(originalBoxes, id), .. Groups(todayBoxes, id)];
            List<(XmlElement Group, List<XmlElement> Rows)?> sources = Pick(groups, candidates);
            if (sources.Any(source => source == null)) {
                continue;
            }
            var expected = new Dictionary<int, List<(int Item, int Min, int Max, int? Weight)>>();
            var groupRolls = new Dictionary<int, (int? SmartDropRate, (int, int)[] DropCounts)>();
            for (int i = 0; i < groups.Count; i++) {
                var rows = new List<(int, int, int, int?)>();
                var nth = new Dictionary<string, int>();
                foreach (XmlElement row in Children(groups[i], "v").Where(ClientListedRows.Available)) {
                    string item = row.GetAttribute("itemID");
                    int n = nth.GetValueOrDefault(item);
                    nth[item] = n + 1;
                    List<XmlElement> same = sources[i]!.Value.Rows.Where(source => source.GetAttribute("itemID") == item).ToList();
                    XmlElement roll = same[Math.Min(n, same.Count - 1)];
                    int min = Int(row, "minCount") is > 0 and var m ? m : 1;
                    int max = Math.Max(min, Int(row, "maxCount"));
                    if (known.Contains(int.Parse(item))) {
                        if (n > 0) {
                            repeatedRows++;
                        }
                        rows.Add((int.Parse(item), min, max, roll.HasAttribute("weight") ? Int(roll, "weight") : null));
                    }
                }
                if (rows.Count > 0) {
                    int groupId = Int(groups[i], "dropGroupID");
                    XmlElement source = sources[i]!.Value.Group;
                    // Wherever the same id holds the client group's items, the rolls are that group's.
                    if (candidates.Any(candidate => candidate.Group.GetAttribute("dropGroupID") == groups[i].GetAttribute("dropGroupID")
                            && Holds(candidate.Rows, groups[i]))) {
                        sameIdGroups++;
                        if (source.GetAttribute("dropGroupID") != groups[i].GetAttribute("dropGroupID")) {
                            wrong.Add($"{id} group {groupId}: model took group {source.GetAttribute("dropGroupID")}");
                        }
                    }
                    expected[groupId] = rows;
                    int[] counts = Ints(source, "dropCount"), probabilities = Ints(source, "dropCountProbability");
                    (int, int)[] dropCounts = counts.Zip(probabilities).ToArray();
                    groupRolls[groupId] = (int.TryParse(source.GetAttribute("smartDropRate"), out int rate) ? rate : null,
                        dropCounts.Length == 0 ? [(1, 100)] : dropCounts);
                }
            }
            if (expected.Count == 0) {
                continue;
            }
            checkedBoxes++;
            if (!table.Entries.TryGetValue(int.Parse(id), out IDictionary<int, IndividualDropItemTable.Entry>? entries)) {
                wrong.Add($"{id} missing");
                continue;
            }
            if (!entries.Keys.Order().SequenceEqual(expected.Keys.Order())) {
                wrong.Add($"{id}: groups {string.Join(",", entries.Keys)}, client {string.Join(",", expected.Keys)}");
                continue;
            }
            foreach ((int groupId, List<(int Item, int Min, int Max, int? Weight)> rows) in expected) {
                IndividualDropItemTable.Entry entry = entries[groupId];
                (int? smartDropRate, (int, int)[] dropCounts) = groupRolls[groupId];
                if ((smartDropRate is { } rate && entry.SmartDropRate != rate)
                        || !entry.DropCounts.Select(count => (count.Count, count.Probability)).SequenceEqual(dropCounts)) {
                    wrong.Add($"{id} group {groupId}: group rolls");
                }
                List<IndividualDropItemTable.Item> items = entry.Items.ToList();
                checkedRows += rows.Count;
                if (items.Count != rows.Count || items.Zip(rows).Any(pair => pair.First.Ids[0] != pair.Second.Item || pair.First.DropCount.Min != pair.Second.Min
                        || pair.First.DropCount.Max != pair.Second.Max || (pair.Second.Weight is { } weight && pair.First.Weight != weight))) {
                    wrong.Add($"{id} group {groupId}");
                }
            }
        }
        TestContext.Out.WriteLine($"{locale}: {checkedBoxes} client boxes with server rolls, {checkedRows} rows ({repeatedRows} repeat an item of their group), "
            + $"{sameIdGroups} groups with a same-id server group");
        Assert.Multiple(() => {
            Assert.That(wrong, Is.Empty, $"{wrong.Count} wrong:\n" + string.Join("\n", wrong.Take(30)));
            Assert.That(checkedBoxes, Is.GreaterThan(0));
            Assert.That(sameIdGroups, Is.GreaterThan(0));
        });
    }

    private static XmlDocument Doc(M2dReader reader, string file) {
        var document = new XmlDocument();
        document.LoadXml(reader.GetString(reader.Files.First(entry => entry.Name.EndsWith(file))));
        return document;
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

    // The box's available server groups with their available rows, in table order.
    private static List<(XmlElement Group, List<XmlElement> Rows)> Groups(Dictionary<string, List<XmlElement>> boxes, string id) =>
        !boxes.TryGetValue(id, out List<XmlElement>? found) ? []
            : found.SelectMany(box => Children(box, "group")).Where(ClientListedRows.Available)
                .Select(group => (group, Children(group, "v").Where(ClientListedRows.Available).ToList()))
                .Where(candidate => candidate.Item2.Count > 0).ToList();

    private static bool Holds(List<XmlElement> rows, XmlElement group) =>
        Children(group, "v").Where(ClientListedRows.Available).Select(row => row.GetAttribute("itemID")).ToHashSet()
            .IsSubsetOf(rows.Select(row => row.GetAttribute("itemID")));

    // Each client group's server group: the same id first (candidates list the original table's groups before today's),
    // then the first group no client group took; null when there is none.
    private static List<(XmlElement Group, List<XmlElement> Rows)?> Pick(List<XmlElement> groups, List<(XmlElement Group, List<XmlElement> Rows)> candidates) {
        var picked = new (XmlElement Group, List<XmlElement> Rows)?[groups.Count];
        var used = new HashSet<XmlElement>();
        for (int i = 0; i < groups.Count; i++) {
            foreach ((XmlElement Group, List<XmlElement> Rows) candidate in candidates) {
                if (candidate.Group.GetAttribute("dropGroupID") == groups[i].GetAttribute("dropGroupID") && Holds(candidate.Rows, groups[i])) {
                    picked[i] = candidate;
                    used.Add(candidate.Group);
                    break;
                }
            }
        }
        for (int i = 0; i < groups.Count; i++) {
            if (picked[i] != null) {
                continue;
            }
            foreach ((XmlElement Group, List<XmlElement> Rows) candidate in candidates) {
                if (!used.Contains(candidate.Group) && Holds(candidate.Rows, groups[i])) {
                    picked[i] = candidate;
                    used.Add(candidate.Group);
                    break;
                }
            }
        }
        return [.. picked];
    }

    private static int[] Ints(XmlElement node, string name) =>
        node.GetAttribute(name).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToArray();

    private static List<XmlElement> Children(XmlElement parent, string name) => parent.ChildNodes.OfType<XmlElement>().Where(element => element.Name == name).ToList();

    private static int Int(XmlElement node, string name) => int.TryParse(node.GetAttribute(name), out int value) ? value : 0;
}
