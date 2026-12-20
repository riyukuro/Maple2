using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Xml;
using System.Xml.Linq;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.Parser;
using Maple2.File.Parser.Xml.Item;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using ClientTables = Ms2.Formats.Tables;

namespace Maple2.Server.Tests.Ingest;

// The set item table as the played client reads it (ClientSetItems, after SetItemTable::LoadSets,
// setitemtable.cpp:105): the bonus parts inside each <set> row, the 16 stats and 4 special abilities a part reads, and
// the rows the client stops at.
public class ClientSetItemsTests {
    // The stat and special ability rows the reader takes the option names and value types from (a part of the client's
    // statstringtable.xml and specialabilitystringtable.xml: pen and the special abilities are rates, valueType 2).
    private static XmlDocument StatTable() => Document("""
        <ms2>
          <key id="0" option="str" valueType="1" /><key id="4" option="hp" valueType="1" /><key id="17" option="cap" valueType="1" />
          <key id="19" option="car" valueType="1" /><key id="23" option="pap" valueType="1" /><key id="31" option="pen" valueType="2" />
        </ms2>
        """);

    private static XmlDocument SpecialTable() => Document("""
        <ms2>
          <key id="7" option="finalAdditionalDamage" valueType="2" /><key id="11" option="sgi_elite" valueType="2" />
          <key id="12" option="sgi_boss" valueType="2" /><key id="25" option="lddincrease" valueType="2" />
        </ms2>
        """);

    private static XmlDocument Document(string xml) {
        var document = new XmlDocument();
        document.LoadXml(xml);
        return document;
    }

    private static SetItemTable Read(string xml, out ClientSetItems.Counts counts) {
        var pick = new ClientTables.RowPick("KR", feature => feature != "Off", _ => 0);
        return ClientSetItems.Read(XElement.Parse(xml), pick, StatTable(), SpecialTable(), new Dictionary<int, string> { [15123101] = "Set" }, out counts);
    }

    [Test]
    public void Read_TakesThePartsInsideTheRow() {
        SetItemTable table = Read("""
            <ms2>
              <set id="15123101" itemIDs="11300451,11400397" optionID="99">
                <part count="5" pen="20" sgi_boss="25" />
                <part count="2" str="9" hp="600" additionalEffectID="90051828,90051829" additionalEffectLevel="1,2" />
              </set>
              <set id="19061201" itemIDs="11300063,11400034" />
            </ms2>
            """, out ClientSetItems.Counts counts);

        SetItemTable.Entry set = table.Entries[15123101];
        Assert.Multiple(() => {
            Assert.That(set.Info.Name, Is.EqualTo("Set"));
            Assert.That(set.Info.ItemIds, Is.EqualTo(new[] { 11300451, 11400397 }));
            // In count order, as GetOptionParts reads them.
            Assert.That(set.Options.Select(part => part.Count), Is.EqualTo(new[] { 2, 5 }));
            Assert.That(set.Options[0].Values[BasicAttribute.Strength], Is.EqualTo(9));
            Assert.That(set.Options[0].Values[BasicAttribute.Health], Is.EqualTo(600));
            Assert.That(set.Options[0].AdditionalEffects, Is.EqualTo(new[] { new SetBonusAdditionalEffect(90051828, 1), new SetBonusAdditionalEffect(90051829, 2) }));
            // pen and sgi_boss are valueType 2: thousandths.
            Assert.That(set.Options[1].Rates[BasicAttribute.Piercing], Is.EqualTo(0.02f));
            Assert.That(set.Options[1].SpecialRates[SpecialAttribute.BossNpcDamage], Is.EqualTo(0.025f));
            Assert.That(set.Options[1].Values, Is.Empty);
            // A row with no parts gives no bonus: the client reads no optionID.
            Assert.That(table.Entries[19061201].Options, Is.Empty);
            Assert.That(counts.Sets, Is.EqualTo(2));
            Assert.That(counts.SetsWithParts, Is.EqualTo(1));
            Assert.That(counts.Parts, Is.EqualTo(2));
            Assert.That(counts.Stats, Is.EqualTo(3));
            Assert.That(counts.Specials, Is.EqualTo(1));
            Assert.That(counts.Effects, Is.EqualTo(2));
            Assert.That(counts.StoppedAt, Is.Null);
        });
    }

    [Test]
    public void Read_LeavesOutWhatTheClientDoesNotRead() {
        SetItemTable table = Read("""
            <ms2>
              <set id="17110837" itemIDs="11800093,12100089">
                <part count="2" cap="70" car="30" />
                <part count="3" pap="5" feature="Off" />
                <part count="4" pap="7" locale="NA" />
              </set>
              <set id="17121101" itemIDs="11800094" locale="NA"><part count="2" str="1" /></set>
            </ms2>
            """, out ClientSetItems.Counts counts);

        Assert.Multiple(() => {
            Assert.That(table.Entries.Keys, Is.EqualTo(new[] { 17110837 }));
            SetBonusMetadata part = table.Entries[17110837].Options.Single();
            Assert.That(part.Values[BasicAttribute.CriticalRate], Is.EqualTo(70));
            // car (statstringtable id 19) is not among the stats a part reads.
            Assert.That(part.Values.ContainsKey(BasicAttribute.CriticalEvasion), Is.False);
            Assert.That(counts.Unread, Is.EqualTo(new Dictionary<string, int> { ["car"] = 1 }));
        });
    }

    [TestCase("""<part count="0" str="1" />""", "set 2 part count 0")]
    [TestCase("""<part count="2" str="1" /><part count="2" str="2" />""", "set 2 part count 2")]
    [TestCase("""<part count="2" additionalEffectID="1,2" additionalEffectLevel="1" />""", "set 2 part count 2")]
    public void Read_StopsAtABadPart(string parts, string stoppedAt) {
        SetItemTable table = Read($"""
            <ms2>
              <set id="1" itemIDs="100"><part count="2" str="1" /></set>
              <set id="2" itemIDs="200">{parts}</set>
              <set id="3" itemIDs="300"><part count="2" str="1" /></set>
            </ms2>
            """, out ClientSetItems.Counts counts);

        Assert.Multiple(() => {
            Assert.That(table.Entries.Keys, Is.EqualTo(new[] { 1 }));
            Assert.That(counts.StoppedAt, Is.EqualTo(stoppedAt));
        });
    }

    [Test]
    public void Read_StopsAtSetIdZero() {
        SetItemTable table = Read("""
            <ms2>
              <set id="1" itemIDs="100" />
              <set id="0" itemIDs="200" />
              <set id="3" itemIDs="300" />
            </ms2>
            """, out ClientSetItems.Counts counts);

        Assert.Multiple(() => {
            Assert.That(table.Entries.Keys, Is.EqualTo(new[] { 1 }));
            Assert.That(counts.StoppedAt, Is.EqualTo("set 0"));
        });
    }

    [Test]
    public void ByItem_ListsTheSetsOfEachItemInFileOrder() {
        SetItemTable table = Read("""
            <ms2>
              <set id="5" itemIDs="100,200" />
              <set id="4" itemIDs="100" />
            </ms2>
            """, out _);

        Dictionary<int, List<int>> byItem = ClientSetItems.ByItem(table);
        Assert.Multiple(() => {
            Assert.That(byItem[100], Is.EqualTo(new[] { 5, 4 }));
            Assert.That(byItem[200], Is.EqualTo(new[] { 5 }));
        });
    }
}

// The ingested set table against the played client's table/setiteminfo.xml, read here attribute by attribute (the
// names SetItemOptionPart::Load reads, setitemoptionpart.cpp:33, with their statstringtable and
// specialabilitystringtable value types), and the items' set ids against its itemIDs. Needs MS2_DATA_FOLDER and
// MS2_PLAYED_CLIENT_XML (PlayedClientData.Open calls Assert.Ignore without them).
[NonParallelizable]
public class ClientSetItemsPlayedDataTests {
    // The part attributes the client reads: basic stats (a rate for valueType 2) and special abilities (all valueType 2).
    private static readonly Dictionary<string, (BasicAttribute? Basic, SpecialAttribute? Special, bool Rate)> Read = new() {
        ["str"] = (BasicAttribute.Strength, null, false),
        ["dex"] = (BasicAttribute.Dexterity, null, false),
        ["int"] = (BasicAttribute.Intelligence, null, false),
        ["luk"] = (BasicAttribute.Luck, null, false),
        ["hp"] = (BasicAttribute.Health, null, false),
        ["asp"] = (BasicAttribute.AttackSpeed, null, false),
        ["msp"] = (BasicAttribute.MovementSpeed, null, false),
        ["atp"] = (BasicAttribute.Accuracy, null, false),
        ["evp"] = (BasicAttribute.Evasion, null, false),
        ["cap"] = (BasicAttribute.CriticalRate, null, false),
        ["ndd"] = (BasicAttribute.Defense, null, false),
        ["pap"] = (BasicAttribute.PhysicalAtk, null, false),
        ["map"] = (BasicAttribute.MagicalAtk, null, false),
        ["par"] = (BasicAttribute.PhysicalRes, null, false),
        ["mar"] = (BasicAttribute.MagicalRes, null, false),
        ["pen"] = (BasicAttribute.Piercing, null, true),
        ["finalAdditionalDamage"] = (null, SpecialAttribute.TotalDamage, true),
        ["sgi_elite"] = (null, SpecialAttribute.EliteNpcDamage, true),
        ["sgi_boss"] = (null, SpecialAttribute.BossNpcDamage, true),
        ["lddincrease"] = (null, SpecialAttribute.RangedDamage, true),
    };

    private static readonly HashSet<string> NotStats = ["count", "additionalEffectID", "additionalEffectLevel", "animationPrefix", "setEffect", "groundAttribute", "feature", "locale"];

    private static SetItemTable Ingest(PlayedClientData opened) {
        var mapper = new TableMapper(opened.Xml, "en", opened.Played, null, opened.Locale);
        return (SetItemTable) typeof(TableMapper).GetMethod("ParseSetItem", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(mapper, null)!;
    }

    // The played rows the client keeps: available, the chosen row per id.
    private static List<XElement> PlayedRows(PlayedClientData opened) {
        XElement root = ClientTableFiles.Root(opened.Played, null, ClientSetItems.TableName)!;
        return ClientTableFiles.RowPick().Collect(root, "set", "id");
    }

    [Test]
    public void EveryPlayedSet_HasTheClientsParts() {
        using PlayedClientData opened = PlayedClientData.Open();
        SetItemTable table = Ingest(opened);
        ClientTables.RowPick pick = ClientTableFiles.RowPick();
        var wrong = new List<string>();
        List<XElement> rows = PlayedRows(opened);
        foreach (XElement row in rows) {
            int id = int.Parse((string) row.Attribute("id")!);
            if (!table.Entries.TryGetValue(id, out SetItemTable.Entry? entry)) {
                wrong.Add($"{id}: not ingested");
                continue;
            }
            string items = (string?) row.Attribute("itemIDs") ?? string.Empty;
            if (items.Replace(" ", string.Empty) != string.Join(",", entry.Info.ItemIds)) wrong.Add($"{id}: items {string.Join(",", entry.Info.ItemIds)}, the client reads {items}");
            List<XElement> parts = row.Elements("part").Where(pick.Available).OrderBy(part => int.Parse((string) part.Attribute("count")!)).ToList();
            if (parts.Count != entry.Options.Length) {
                wrong.Add($"{id}: {entry.Options.Length} parts, the client reads {parts.Count}");
                continue;
            }
            foreach ((XElement part, SetBonusMetadata bonus) in parts.Zip(entry.Options)) {
                var values = new Dictionary<BasicAttribute, long>();
                var rates = new Dictionary<BasicAttribute, float>();
                var specialRates = new Dictionary<SpecialAttribute, float>();
                foreach (XAttribute attribute in part.Attributes().Where(attribute => !NotStats.Contains(attribute.Name.LocalName))) {
                    if (!Read.TryGetValue(attribute.Name.LocalName, out var stat)) continue;
                    int value = int.Parse(attribute.Value);
                    if (value == 0) continue;
                    if (stat.Special is { } special) specialRates[special] = value / 1000f;
                    else if (stat.Rate) rates[stat.Basic!.Value] = value / 1000f;
                    else values[stat.Basic!.Value] = value;
                }
                string effects = $"{(string?) part.Attribute("additionalEffectID")}/{(string?) part.Attribute("additionalEffectLevel")}";
                string ingestedEffects = $"{string.Join(",", bonus.AdditionalEffects.Select(effect => effect.Id))}/{string.Join(",", bonus.AdditionalEffects.Select(effect => effect.Level))}";
                string Text<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> stats) where TKey : notnull =>
                    string.Join(",", stats.OrderBy(stat => stat.Key.ToString()).Select(stat => $"{stat.Key}={stat.Value}"));
                if (bonus.Count != int.Parse((string) part.Attribute("count")!)
                    || Text(bonus.Values) != Text(values) || Text(bonus.Rates) != Text(rates)
                    || Text(bonus.SpecialRates) != Text(specialRates) || bonus.SpecialValues.Count > 0
                    || (effects != "/" && effects != ingestedEffects)) {
                    wrong.Add($"{id} part {bonus.Count}: {Text(bonus.Values)} {Text(bonus.Rates)} {Text(bonus.SpecialRates)} {ingestedEffects}, "
                        + $"the client reads {part}");
                }
            }
        }
        TestContext.Progress.WriteLine($"played sets checked {rows.Count}, ingested {table.Entries.Count}, differ {wrong.Count}"
            + (wrong.Count > 0 ? $" ({string.Join(" | ", wrong.Take(3))})" : string.Empty));
        Assert.Multiple(() => {
            Assert.That(rows, Has.Count.GreaterThan(900));
            Assert.That(table.Entries, Has.Count.EqualTo(rows.Count));
            Assert.That(wrong, Is.Empty, string.Join("\n", wrong.Take(10)));
            if (opened.Locale == "KR") {
                // A costume set: the pack's optionID gave it a bonus the client has no part for.
                Assert.That(table.Entries[19061201].Options, Is.Empty);
                // car on the row is not read: critical rate only.
                Assert.That(table.Entries[17110837].Options.Single().Values.Keys, Is.EqualTo(new[] { BasicAttribute.CriticalRate }));
                // Only in the played client, with pen and a special ability as rates.
                SetBonusMetadata added = table.Entries[19110703].Options.Single();
                Assert.That(added.Values[BasicAttribute.Health], Is.EqualTo(600));
                Assert.That(added.Rates[BasicAttribute.Piercing], Is.EqualTo(0.015f));
                Assert.That(added.SpecialRates[SpecialAttribute.BossNpcDamage], Is.EqualTo(0.025f));
                Assert.That(table.Entries[21042701].Info.Name, Is.Not.Empty);
                // The client's item ids, and no set only the pack has.
                Assert.That(table.Entries[19061229].Info.ItemIds, Does.Contain(11300060));
                Assert.That(table.Entries.ContainsKey(17121101), Is.False);
            }
        });
    }

    [Test]
    public void EveryItem_ListsTheClientsSets() {
        using PlayedClientData opened = PlayedClientData.Open();
        var expected = new Dictionary<int, List<int>>();
        foreach (XElement row in PlayedRows(opened)) {
            foreach (string item in ((string?) row.Attribute("itemIDs") ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                (expected.TryGetValue(int.Parse(item), out List<int>? sets) ? sets : expected[int.Parse(item)] = []).Add(int.Parse((string) row.Attribute("id")!));
            }
        }
        // An item takes the sets of its origin item when it has one (SetItemRules.SetKey, CItemData::GetOriginOrItemId on
        // the client's own item data): the played row's originID (0 = the item id) for every item the played client keeps
        // a row of, the pack's only for the others.
        var origins = new Dictionary<int, int>();
        foreach ((int id, _, ItemData data) in new ItemParser(opened.Xml, "en").Parse()) {
            origins.TryAdd(id, data.basic.originID);
        }
        Func<XmlElement, bool> available = node =>
            FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"));
        var playedOrigins = new Dictionary<int, int>();
        foreach (PackFileEntry file in opened.Played.Files.Where(file => PlayedClientItems.IsItemFile(file.Name))) {
            foreach (XmlElement row in opened.Played.GetXmlDocument(file).DocumentElement?.SelectNodes("item")?.OfType<XmlElement>() ?? []) {
                if (!int.TryParse(row.GetAttribute("id"), out int id) || playedOrigins.ContainsKey(id)) continue;
                XmlElement? environment = PlayedNpcStats.SelectEnvironment(row, available,
                    feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature), FeatureLocaleFilter.Locale);
                if (environment != null) playedOrigins[id] = int.TryParse(environment["basic"]?.GetAttribute("originID"), out int origin) ? origin : 0;
            }
        }
        var items = new ItemMapper(opened.Xml, "en", false, opened.Played);
        items.Process();
        var wrong = new List<string>();
        int checkedItems = 0, byOrigin = 0, packKeyDiffers = 0;
        foreach (ItemMetadata item in items.Results) {
            int origin = playedOrigins.TryGetValue(item.Id, out int playedOrigin) ? playedOrigin : origins.GetValueOrDefault(item.Id);
            int key = SetItemRules.SetKey(item.Id, origin);
            string want = string.Join(",", expected.GetValueOrDefault(key) ?? []);
            string have = string.Join(",", item.Property.SetOptionIds);
            if (want.Length > 0) checkedItems++;
            if (want.Length > 0 && key != item.Id) byOrigin++;
            // The items whose pack origin would give another list than the client's (the pack keying is wrong for them).
            if (origins.TryGetValue(item.Id, out int packOrigin)
                && want != string.Join(",", expected.GetValueOrDefault(SetItemRules.SetKey(item.Id, packOrigin)) ?? [])) packKeyDiffers++;
            if (want != have) wrong.Add($"{item.Id}: {have}, the client lists {want} (origin {origin})");
        }
        TestContext.Progress.WriteLine($"items in played sets {checkedItems} ({byOrigin} by origin, {packKeyDiffers} another list by the pack's origin), differ {wrong.Count}"
            + (wrong.Count > 0 ? $" ({string.Join(" | ", wrong.Take(3))})" : string.Empty));
        Assert.Multiple(() => {
            Assert.That(checkedItems, Is.GreaterThan(2000));
            Assert.That(packKeyDiffers, Is.GreaterThan(0), "no item tells the played origin from the pack's");
            Assert.That(wrong, Is.Empty, string.Join("\n", wrong.Take(10)));
        });
    }
}
