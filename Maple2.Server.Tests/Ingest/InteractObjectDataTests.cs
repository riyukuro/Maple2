using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// Every row of the data pack's interact object tables (table/interactobject.xml, table/interactobject_mastery.xml)
// as the ingest maps it, against the row's own XML: its <item code consume rank> and its <quest maskQuestID
// maskQuestState> ranges. Only rows held once and with no feature or locale are compared, the ones the ingest takes
// whatever its filter. Needs MS2_DATA_FOLDER (the data pack's folder, with Xml.m2d): the test calls Assert.Ignore
// without it, so CI runs none of it.
[NonParallelizable]
public class InteractObjectDataTests {
    private static readonly string[] Files = ["table/interactobject_mastery.xml", "table/interactobject.xml"];

    private static (Dictionary<int, XmlElement> Rows, InteractObjectTable Table) Load() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        var rows = new Dictionary<int, XmlElement>();
        var seen = new HashSet<int>();
        foreach (string name in Files) {
            XmlDocument doc = reader.GetXmlDocument(reader.Files.First(file => file.Name == name));
            foreach (XmlElement row in doc.SelectNodes("//interact")!.OfType<XmlElement>()) {
                int id = int.Parse(row.GetAttribute("id"));
                if (!seen.Add(id) || row.HasAttribute("feature") || row.HasAttribute("locale")) {
                    rows.Remove(id);
                    continue;
                }
                rows[id] = row;
            }
        }
        var mapper = new TableMapper(reader, "en");
        MethodInfo parse = typeof(TableMapper).GetMethod("ParseInteractObject", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (rows, (InteractObjectTable) parse.Invoke(mapper, null)!);
    }

    private static int Int(XmlElement? element, string attribute) {
        return int.TryParse(element?.GetAttribute(attribute), out int value) ? value : 0;
    }

    // The ranges the client reads from <quest maskQuestID maskQuestState> (ParseQuestMask, FUN_140764760): one per "|"
    // part whose two lists hold as many numbers (CString::Tokenize skips empty ones, so "a,b," is "a,b"), the second
    // pair 0 when a part holds one number. KR and NA hold "a,b," / "c,d", "a,b" / "c,d,", "a" / "c,d" and "a" / "c".
    private static List<QuestMaskNpcTable.Range> ClientRanges(XmlElement? quest) {
        var result = new List<QuestMaskNpcTable.Range>();
        string[] starts = (quest?.GetAttribute("maskQuestID") ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries);
        string[] ends = (quest?.GetAttribute("maskQuestState") ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries);
        if (starts.Length != ends.Length) {
            return result;
        }
        for (int i = 0; i < starts.Length; i++) {
            int[] ids = starts[i].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
            int[] states = ends[i].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
            if (ids.Length == states.Length && ids.Length > 0) {
                result.Add(new QuestMaskNpcTable.Range(ids[0], states[0], ids.ElementAtOrDefault(1), states.ElementAtOrDefault(1)));
            }
        }
        return result;
    }

    [Test]
    public void EveryRow_ItsItemAndQuestMask() {
        (Dictionary<int, XmlElement> rows, InteractObjectTable table) = Load();
        var failures = new List<string>();
        int items = 0, quests = 0;
        foreach ((int id, XmlElement row) in rows) {
            if (!table.Entries.TryGetValue(id, out InteractObjectMetadata? metadata)) {
                failures.Add($"{id}: not mapped");
                continue;
            }
            var item = row["item"];
            if (Int(item, "code") != 0) {
                items++;
                if (metadata.Item.Id != Int(item, "code") || metadata.Item.Amount != Int(item, "consume") || metadata.Item.Rarity != Int(item, "rank")) {
                    failures.Add($"{id}: item {metadata.Item}");
                }
            }

            List<QuestMaskNpcTable.Range> expected = ClientRanges(row["quest"]);
            IReadOnlyList<QuestMaskNpcTable.Range>? ranges = metadata.Gates?.Quest?.Ranges;
            if (expected.Count > 0) {
                quests++;
            }
            if (expected.Count == 0 ? ranges != null : ranges == null || !ranges.SequenceEqual(expected)) {
                failures.Add($"{id}: quest mask {string.Join(" ", expected)} mapped {(ranges == null ? "none" : string.Join(" ", ranges))}");
            }
        }
        TestContext.Out.WriteLine($"{rows.Count} rows, {items} with an item, {quests} with a quest mask");
        Assert.Multiple(() => {
            Assert.That(failures, Is.Empty);
            Assert.That(rows, Has.Count.GreaterThan(3000));
            Assert.That(quests, Is.GreaterThan(500));
        });
    }
}
