using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Numerics;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Ingest;

// Every row of the data pack's interact object tables (table/interactobject.xml, table/interactobject_mastery.xml)
// as the ingest maps it, against the row's own XML: its <item code consume rank>, its <quest maskQuestID
// maskQuestState> ranges, its <reward> and its <drop objectLevel>. Only rows held once and with no feature or locale are compared, the ones the ingest takes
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
    // The exp type the XML names; an unknown name or a number fails the row.
    private static ExpType Type(XmlElement reward, string attribute, List<string> failures, int id) {
        string text = reward.GetAttribute(attribute);
        if (text.Length == 0) {
            return ExpType.none;
        }
        if (text.All(char.IsAsciiDigit) || !Enum.TryParse(text, ignoreCase: true, out ExpType type)) {
            failures.Add($"{id}: exp type {text}");
            return ExpType.none;
        }
        return type;
    }

    private static float Rate(XmlElement reward, string attribute) =>
        float.TryParse(reward.GetAttribute(attribute), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : 0;

    // <reward exp expType relativeExpRate firstExpType firstRelativeExpRate> (iodata.cpp:222-240), none when it gives
    // nothing; <drop objectLevel> as atoi reads it ("mapLevel" and "DungeonLevel" -1, the field's level), 48 included.
    [Test]
    public void EveryRow_ItsRewardAndObjectLevel() {
        (Dictionary<int, XmlElement> rows, InteractObjectTable table) = Load();
        var failures = new List<string>();
        int fixedExp = 0, typed = 0, dungeonBoss = 0, level48 = 0;
        foreach ((int id, XmlElement row) in rows) {
            if (!table.Entries.TryGetValue(id, out InteractObjectMetadata? metadata)) {
                failures.Add($"{id}: not mapped");
                continue;
            }
            InteractObjectMetadataReward? expected = null;
            if (row["reward"] is { } reward) {
                long exp = long.TryParse(reward.GetAttribute("exp"), out long value) ? value : 0;
                var full = new InteractObjectMetadataReward(exp, Type(reward, "firstExpType", failures, id), Rate(reward, "firstRelativeExpRate"),
                    Type(reward, "expType", failures, id), Rate(reward, "relativeExpRate"));
                bool first = full.FirstExpType != ExpType.none && full.FirstRate > 0;
                bool main = full.ExpType != ExpType.none && full.Rate > 0;
                if (exp != 0 || first || main) {
                    expected = full;
                }
                fixedExp += exp != 0 ? 1 : 0;
                typed += main ? 1 : 0;
                dungeonBoss += main && full.ExpType == ExpType.dungeonBoss ? 1 : 0;
            }
            if (metadata.Reward != expected) {
                failures.Add($"{id}: reward {expected} mapped {metadata.Reward}");
            }

            string text = row["drop"]?.GetAttribute("objectLevel") ?? "";
            Match number = Regex.Match(text, "^[+-]?[0-9]+");
            int level = text is "mapLevel" or "DungeonLevel" ? -1 : number.Success ? int.Parse(number.Value) : 0;
            level48 += level == 48 ? 1 : 0;
            if (metadata.Drop.ObjectLevel != level) {
                failures.Add($"{id}: objectLevel {text} mapped {metadata.Drop.ObjectLevel}");
            }
        }
        TestContext.Out.WriteLine($"{fixedExp} with a fixed exp, {typed} with an exp type ({dungeonBoss} dungeon boss), {level48} at objectLevel 48");
        Assert.Multiple(() => {
            Assert.That(failures, Is.Empty);
            Assert.That(fixedExp, Is.GreaterThanOrEqualTo(15));
            Assert.That(dungeonBoss, Is.GreaterThan(10));
            Assert.That(level48, Is.GreaterThan(0));
        });
    }

    // Whole-list sweep (GitHub issue #201): every interact object row with resetTime > 0 that any trigger's initial
    // state sets to Normal (state 0) must stay Normal after the first field tick instead of flipping to Reactable.
    [Test]
    public void InitialTriggerNormalObjects_StayNormalAfterFirstTick() {
        (_, InteractObjectTable table) = Load();
        string root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER")!;
        using var reader = new M2dReader(Path.Combine(root, "Xml.m2d"));

        var maps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new SortedSet<int>();
        foreach (var file in reader.Files) {
            if (!file.Name.StartsWith("trigger/", StringComparison.OrdinalIgnoreCase)
                || !file.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            XmlDocument doc;
            try {
                doc = reader.GetXmlDocument(file);
            } catch {
                continue;
            }
            XmlElement? firstState = doc.SelectSingleNode("//state") as XmlElement;
            if (firstState == null) {
                continue;
            }
            foreach (XmlElement action in firstState.SelectNodes(".//action")!.OfType<XmlElement>()) {
                string translated = TriggerTranslate.TranslateAction(action.GetAttribute("name"));
                if (!translated.Equals("Set Interact Object", StringComparison.OrdinalIgnoreCase)
                    && !translated.Equals("set_interact_object", StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }
                string stateText = action.HasAttribute("arg2") ? action.GetAttribute("arg2") : action.GetAttribute("state");
                if (!int.TryParse(stateText, out int stateValue) || stateValue != 0) {
                    continue;
                }
                string idsText = action.HasAttribute("arg1") ? action.GetAttribute("arg1") : action.GetAttribute("trigger_ids");
                foreach (string part in idsText.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries)) {
                    if (int.TryParse(part.Trim(), out int id)
                        && table.Entries.TryGetValue(id, out InteractObjectMetadata? row)
                        && row.Time.Reset > 0) {
                        string[] segs = file.Name.Split('/');
                        if (segs.Length >= 2) {
                            maps.Add(segs[1]);
                        }
                        ids.Add(id);
                    }
                }
            }
        }

        var session = new TestGameSession();
        session.Start();
        long tick1 = Environment.TickCount64 + 1000;
        var failures = new List<string>();
        foreach (int id in ids) {
            InteractObjectMetadata row = table.Entries[id];
            var mesh = new Ms2InteractMesh(id, Vector3.Zero, Vector3.Zero);
            FieldInteract interact = session.Session.Field!.AddInteract(mesh, new InteractMeshObject($"obj-{id}", mesh), row)!;
            interact.SetState(InteractState.Normal);
            interact.Update(tick1);
            if (interact.State != InteractState.Normal) {
                failures.Add($"{id} (reset={row.Time.Reset}): state {interact.State} after tick 1");
            }
        }
        TestContext.Out.WriteLine($"initial-state Normal with resetTime>0: {ids.Count} distinct ids across {maps.Count} maps, {failures.Count} failures");
        Assert.Multiple(() => {
            Assert.That(ids.Count, Is.GreaterThanOrEqualTo(200));
            Assert.That(maps.Count, Is.GreaterThanOrEqualTo(75));
            Assert.That(failures, Is.Empty);
        });
    }
}
