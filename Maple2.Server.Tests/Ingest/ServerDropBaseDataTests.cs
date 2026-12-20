using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.File.Parser;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The drop base on the played path (ServerDropTable.OriginalBase): a box the played client's table does not list (so
// neither ClientDropRolls nor ClientDropBoxes touches it) holds the original KMS table's groups and items when that
// table has the box, and today's when it lacks it. The rows are read here with XmlDocument and the ingest's locale and
// feature test, apart from the reader under test; items the played client has no item data for are left out as the
// ingest leaves them out.
// Needs MS2_DATA_FOLDER and MS2_PLAYED_CLIENT_XML (PlayedClientData): Assert.Ignore without them.
[NonParallelizable]
public class ServerDropBaseDataTests {
    private const string OriginalFile = "table/Server/individualItemDrop_Final_Backup.xml";
    private const string TodayFile = "table/Server/individualItemDrop_Final.xml";

    [Test]
    public void DropBoxes_TakeTheOriginalTablesBoxElseTodays() {
        using PlayedClientData data = PlayedClientData.Open();
        M2dReader server = data.Server, played = data.Played;
        var mapper = new ServerTableMapper(server, data.Xml, played);
        var table = (IndividualDropItemTable) typeof(ServerTableMapper).GetMethod("ParseIndividualItemDropTable", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(mapper, null)!;
        XmlDocument client = ClientListedRows.PlayedTable(played, data.Locale, "individualitemdrop_final.xml")!;
        var clientIds = Children(client.DocumentElement!, "dropBox").Select(box => box.GetAttribute("dropBoxID")).ToHashSet();
        Dictionary<string, List<XmlElement>> originalBoxes = Boxes(Doc(server, OriginalFile)), todayBoxes = Boxes(Doc(server, TodayFile));
        HashSet<int> known = PlayedItemIndex.Of(played).Ids;

        int fromOriginal = 0, keptToday = 0, differing = 0;
        var wrong = new List<string>();
        foreach ((string id, List<XmlElement> today) in todayBoxes) {
            if (clientIds.Contains(id)) {
                continue;
            }
            bool inOriginal = originalBoxes.TryGetValue(id, out List<XmlElement>? original);
            SortedSet<string> expected = Items(inOriginal ? original! : today, known);
            if (inOriginal) {
                fromOriginal++;
                if (!Items(today, known).SetEquals(expected)) {
                    differing++;
                }
            } else {
                keptToday++;
            }
            var actual = new SortedSet<string>(StringComparer.Ordinal);
            if (table.Entries.TryGetValue(int.Parse(id), out IDictionary<int, IndividualDropItemTable.Entry>? groups)) {
                foreach ((int groupId, IndividualDropItemTable.Entry entry) in groups) {
                    foreach (IndividualDropItemTable.Item item in entry.Items) {
                        actual.Add($"{groupId}:{item.Ids[0]}:{item.Weight}:{item.ProperJobWeight}");
                    }
                }
            }
            if (!actual.SetEquals(expected)) {
                wrong.Add($"{id} ({(inOriginal ? "original" : "today")}): expected {string.Join(" ", expected.Take(8))}, ingested {string.Join(" ", actual.Take(8))}");
            }
        }
        TestContext.Out.WriteLine($"boxes the client does not list: {fromOriginal} in the original table ({differing} with other items or weights than today's), {keptToday} only in today's");
        Assert.Multiple(() => {
            Assert.That(differing, Is.GreaterThan(0), "no box tells the two tables apart");
            Assert.That(keptToday, Is.GreaterThan(0), "no box only in today's table");
            Assert.That(wrong, Is.Empty, $"{wrong.Count} boxes: {string.Join("; ", wrong.Take(10))}");
        });
    }

    // An item box the played client lists holds what its box dialog shows: per group, the client's available items
    // (groups compared as item sets, group ids aside), whichever table the box came from. A client box whose groups
    // repeat a group id is left out and counted: the server keys a box's groups by id (the reader keeps the last group
    // of an id), so it cannot hold them as listed (the weapon boxes 320000063 and others, whose original server box
    // repeats the id the same way).
    [Test]
    public void ClientListedItemBoxes_HoldTheClientsGroups() {
        using PlayedClientData data = PlayedClientData.Open();
        M2dReader server = data.Server, played = data.Played;
        IndividualDropItemTable table = Ingested(data);
        XmlDocument client = ClientListedRows.PlayedTable(played, data.Locale, "individualitemdrop_final.xml")!;
        HashSet<string> itemBoxes = ItemBoxDropIds.Collect(data.Xml, played, new ServerTableParser(server).ParseGlobalDropItemBox().Select(entry => entry.Id).ToHashSet());
        HashSet<int> known = PlayedItemIndex.Of(played).Ids;

        int checkedBoxes = 0;
        var wrong = new List<string>();
        var repeatedIds = new List<string>();
        foreach ((string id, List<XmlElement> boxes) in Boxes(client)) {
            if (!itemBoxes.Contains(id)) {
                continue;
            }
            List<string> groupIds = boxes.SelectMany(box => Children(box, "group").Where(ClientListedRows.Available))
                .Where(group => Children(group, "v").Any(ClientListedRows.Available)).Select(group => group.GetAttribute("dropGroupID")).ToList();
            if (groupIds.Distinct().Count() < groupIds.Count) {
                repeatedIds.Add(id);
                continue;
            }
            List<string> expected = boxes.SelectMany(box => Children(box, "group").Where(ClientListedRows.Available))
                .Select(group => ItemSet(Children(group, "v").Where(ClientListedRows.Available)
                    .Where(row => PlayedClientItems.Known([Number(row, "itemID"), Number(row, "itemID2")], known))
                    .SelectMany(row => new[] { Number(row, "itemID"), Number(row, "itemID2") })))
                .Where(set => set.Length > 0).Order(StringComparer.Ordinal).ToList();
            if (expected.Count == 0) {
                continue;
            }
            checkedBoxes++;
            List<string> actual = Groups(table, int.Parse(id)).Values.Order(StringComparer.Ordinal).ToList();
            if (!actual.SequenceEqual(expected)) {
                wrong.Add($"{id}: client [{string.Join("] [", expected.Take(4))}], ingested [{string.Join("] [", actual.Take(4))}]");
            }
        }
        TestContext.Out.WriteLine($"item boxes the client lists: {checkedBoxes} checked, {repeatedIds.Count} left out for a repeated group id ({string.Join(" ", repeatedIds)})");
        Assert.Multiple(() => {
            Assert.That(checkedBoxes, Is.GreaterThan(100));
            Assert.That(repeatedIds, Has.Count.LessThan(20), "client boxes with a repeated group id");
            Assert.That(wrong, Is.Empty, $"{wrong.Count} boxes: {string.Join("; ", wrong.Take(10))}");
        });
    }

    // The boxes the review found off the client's dialog after the original drop base: the adventure reward box's
    // group 2 is 40100032 (x28 on KR), the prestige reward box gives its 7 rewards (not 12), and the bonus box has the
    // client's 8 groups without the original's 40100043.
    [Test]
    public void ReviewedItemBoxes_FollowTheClient() {
        using PlayedClientData data = PlayedClientData.Open();
        IndividualDropItemTable table = Ingested(data);
        Dictionary<int, string> box1228 = Groups(table, 330001228), box2623 = Groups(table, 330002623), box1968 = Groups(table, 330001968);
        Assert.Multiple(() => {
            Assert.That(box1228.GetValueOrDefault(2), Is.EqualTo("40100032"));
            Assert.That(table.Entries[330001228][2].Items.Single().DropCount.Min, Is.EqualTo(28));
            Assert.That(box2623, Has.Count.EqualTo(7));
            Assert.That(box1968, Has.Count.EqualTo(8));
            Assert.That(box1968.Values.SelectMany(set => set.Split(' ')), Has.No.Member("40100043"));
        });
    }

    private static IndividualDropItemTable Ingested(PlayedClientData data) {
        var mapper = new ServerTableMapper(data.Server, data.Xml, data.Played);
        return (IndividualDropItemTable) typeof(ServerTableMapper).GetMethod("ParseIndividualItemDropTable", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(mapper, null)!;
    }

    // An ingested box's non-empty groups by id, each as its sorted item ids.
    private static Dictionary<int, string> Groups(IndividualDropItemTable table, int id) {
        var groups = new Dictionary<int, string>();
        if (table.Entries.TryGetValue(id, out IDictionary<int, IndividualDropItemTable.Entry>? entries)) {
            foreach ((int groupId, IndividualDropItemTable.Entry entry) in entries) {
                string set = ItemSet(entry.Items.SelectMany(item => item.Ids));
                if (set.Length > 0) {
                    groups[groupId] = set;
                }
            }
        }
        return groups;
    }

    private static string ItemSet(IEnumerable<int> ids) => string.Join(" ", ids.Where(id => id != 0).Distinct().Order());

    // A box's available groups and rows as "group:item:weight:job weight", rows naming an item the played client lacks left out. The
    // box element's own attributes are not tested: the server table's reader does not read them (a box's feature, as
    // on 510000041, is not read in either table).
    private static SortedSet<string> Items(IEnumerable<XmlElement> boxes, HashSet<int> known) {
        var items = new SortedSet<string>(StringComparer.Ordinal);
        foreach (XmlElement box in boxes) {
            foreach (XmlElement group in Children(box, "group").Where(ClientListedRows.Available)) {
                // The reader keeps one row per item of a group, the last (a locale or feature row overrides the plain one).
                var rows = new Dictionary<int, string>();
                foreach (XmlElement row in Children(group, "v").Where(ClientListedRows.Available)) {
                    int item = Number(row, "itemID"), item2 = Number(row, "itemID2");
                    if (PlayedClientItems.Known([item, item2], known)) {
                        rows[item] = $"{group.GetAttribute("dropGroupID")}:{item}:{Number(row, "weight")}:{Number(row, "properJobWeight")}";
                    }
                }
                items.UnionWith(rows.Values);
            }
        }
        return items;
    }

    private static int Number(XmlElement row, string name) => int.TryParse(row.GetAttribute(name), out int value) ? value : 0;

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

    private static IEnumerable<XmlElement> Children(XmlElement parent, string name) =>
        parent.ChildNodes.OfType<XmlElement>().Where(element => element.Name == name);
}
