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
// their items (the original KMS table first, then today's) holds the client's groups and rows, in order, with the
// client's counts and that server group's weights and drop counts. The rows are read here with XmlDocument and the
// ingest's locale and feature test, apart from the reader under test; items the played client has no item data for
// are left out as the ingest leaves them out.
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
        Dictionary<string, XmlElement> originalBoxes = Boxes(original), todayBoxes = Boxes(today);
        var wrong = new List<string>();
        int checkedBoxes = 0, checkedRows = 0;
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
            List<List<XmlElement>?> sources = groups.Select(group => Source(originalBoxes, id, group) ?? Source(todayBoxes, id, group)).ToList();
            if (sources.Any(source => source == null)) {
                continue;
            }
            var expected = new Dictionary<int, List<(int Item, int Min, int Max, int? Weight)>>();
            for (int i = 0; i < groups.Count; i++) {
                var rows = new List<(int, int, int, int?)>();
                var nth = new Dictionary<string, int>();
                foreach (XmlElement row in Children(groups[i], "v").Where(ClientListedRows.Available)) {
                    string item = row.GetAttribute("itemID");
                    int n = nth.GetValueOrDefault(item);
                    nth[item] = n + 1;
                    List<XmlElement> same = sources[i]!.Where(source => source.GetAttribute("itemID") == item).ToList();
                    XmlElement roll = same[Math.Min(n, same.Count - 1)];
                    int min = Int(row, "minCount") is > 0 and var m ? m : 1;
                    int max = Math.Max(min, Int(row, "maxCount"));
                    if (known.Contains(int.Parse(item))) {
                        // The server's table reader keeps one row per item of a group, the last, where the first was.
                        (int, int, int, int?) value = (int.Parse(item), min, max, roll.HasAttribute("weight") ? Int(roll, "weight") : null);
                        int at = rows.FindIndex(kept => kept.Item1 == value.Item1);
                        if (at >= 0) {
                            rows[at] = value;
                        } else {
                            rows.Add(value);
                        }
                    }
                }
                if (rows.Count > 0) {
                    expected[Int(groups[i], "dropGroupID")] = rows;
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
                List<IndividualDropItemTable.Item> items = entries[groupId].Items.ToList();
                checkedRows += rows.Count;
                if (items.Count != rows.Count || items.Zip(rows).Any(pair => pair.First.Ids[0] != pair.Second.Item || pair.First.DropCount.Min != pair.Second.Min
                        || pair.First.DropCount.Max != pair.Second.Max || (pair.Second.Weight is { } weight && pair.First.Weight != weight))) {
                    wrong.Add($"{id} group {groupId}");
                }
            }
        }
        TestContext.Out.WriteLine($"{locale}: {checkedBoxes} client boxes with server rolls, {checkedRows} rows");
        Assert.Multiple(() => {
            Assert.That(wrong, Is.Empty, $"{wrong.Count} wrong:\n" + string.Join("\n", wrong.Take(30)));
            Assert.That(checkedBoxes, Is.GreaterThan(0));
        });
    }

    private static XmlDocument Doc(M2dReader reader, string file) {
        var document = new XmlDocument();
        document.LoadXml(reader.GetString(reader.Files.First(entry => entry.Name.EndsWith(file))));
        return document;
    }

    private static Dictionary<string, XmlElement> Boxes(XmlDocument document) {
        var boxes = new Dictionary<string, XmlElement>();
        foreach (XmlElement box in Children(document.DocumentElement!, "dropBox")) {
            boxes.TryAdd(box.GetAttribute("dropBoxID"), box);
        }
        return boxes;
    }

    // The available rows of the first available server group of the box that has every item of the client group.
    private static List<XmlElement>? Source(Dictionary<string, XmlElement> boxes, string id, XmlElement group) {
        if (!boxes.TryGetValue(id, out XmlElement? box)) {
            return null;
        }
        var items = Children(group, "v").Where(ClientListedRows.Available).Select(row => row.GetAttribute("itemID")).ToHashSet();
        foreach (XmlElement serverGroup in Children(box, "group").Where(ClientListedRows.Available)) {
            List<XmlElement> rows = Children(serverGroup, "v").Where(ClientListedRows.Available).ToList();
            if (rows.Count > 0 && items.IsSubsetOf(rows.Select(row => row.GetAttribute("itemID")))) {
                return rows;
            }
        }
        return null;
    }

    private static List<XmlElement> Children(XmlElement parent, string name) => parent.ChildNodes.OfType<XmlElement>().Where(element => element.Name == name).ToList();

    private static int Int(XmlElement node, string name) => int.TryParse(node.GetAttribute(name), out int value) ? value : 0;
}
