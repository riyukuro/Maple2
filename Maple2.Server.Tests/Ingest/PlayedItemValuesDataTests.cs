using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.File.IO.Crypto.Common;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;

namespace Maple2.Server.Tests.Ingest;

// Every item the played client has item data for (MS2_PLAYED_CLIENT_XML) is ingested with the values the client reads
// from its own row (ItemLimit::Load and ItemProperty::Load, commonfiles/itemdatastruct.cpp:567-590 and :1120-1160),
// also when the data pack has the item with other values: sell prices (a single price at every rarity, no custom
// price), transfer type (the global one under the GlobalTransferType feature), enableBreak, gearScore, the repack
// counts, the socket data id, level limit, category, gender limit, job limit, disabled job limit, recommended jobs, shop
// sell, slot max and remake disable.
// The expected values are read straight from the played xml, with the client's defaults for an attribute left out
// (ItemLimit(), :559; ItemProperty(), :1114). Needs MS2_DATA_FOLDER (with Xml.m2d) and MS2_PLAYED_CLIENT_XML: the test
// calls Assert.Ignore without them, so CI runs none of it.
[NonParallelizable]
public class PlayedItemValuesDataTests {
    [Test]
    public void EveryPlayedItem_HasTheClientsValues() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath)) {
            Assert.Ignore("MS2_PLAYED_CLIENT_XML is not set to the played client's Xml.m2d");
        }
        using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        using var played = new M2dReader(playedPath!);
        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            // The filter the ingest sets (Program.cs): the pack's feature table, then the played client's.
            Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
            Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
            Filter.Load(reader, locale, env);
            FeatureLevels.Apply();
            Dictionary<string, int>? playedFeatures = FeatureLevels.PlayedEnabled(played, locale, env, out int level);
            Assert.That(playedFeatures != null && level > 0, Is.True, $"the played client has no {env} level for {locale}");
            FeatureLocaleFilter.Features = playedFeatures!;
            PackTables.Load(reader, locale);

            bool global = FeatureLocaleFilter.FeatureEnabled("GlobalTransferType");
            bool skinSocket = FeatureLocaleFilter.FeatureEnabled("SkinSocket");
            Func<XmlElement, bool> available = node =>
                FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"));
            // The environment the client keeps of each item, from the first file that has one.
            var environments = new Dictionary<int, XmlElement>();
            foreach (PackFileEntry file in played.Files.Where(file => PlayedClientItems.IsItemFile(file.Name))) {
                foreach (XmlElement item in played.GetXmlDocument(file).DocumentElement?.SelectNodes("item")?.OfType<XmlElement>() ?? []) {
                    if (!int.TryParse(item.GetAttribute("id"), out int id) || environments.ContainsKey(id)) continue;
                    XmlElement? environment = PlayedNpcStats.SelectEnvironment(item, available,
                        feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature), FeatureLocaleFilter.Locale);
                    if (environment != null) environments[id] = environment;
                }
            }

            var items = new ItemMapper(reader, "en", false, played);
            items.Process();
            var wrong = new SortedDictionary<string, List<string>>();
            int checkedItems = 0;
            foreach (ItemMetadata item in items.Results) {
                if (!environments.TryGetValue(item.Id, out XmlElement? environment)) continue;
                checkedItems++;
                XmlElement? property = environment["property"];
                XmlElement? limit = environment["limit"];
                string Attribute(XmlElement? element, string name) => element?.GetAttribute(name) ?? string.Empty;
                int Int(XmlElement? element, string name, int fallback) =>
                    int.TryParse(Attribute(element, name), out int value) ? value : fallback;
                // A flag attribute is 1 or true (remakeDisable="true").
                bool Flag(XmlElement? element, string name) => Attribute(element, name) is var text && (text == "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase));
                int Global(XmlElement? element, string own, string globalName, int fallback) =>
                    global && element?.HasAttribute(globalName) == true ? Int(element, globalName, fallback) : Int(element, own, fallback);
                int[] Ints(string text) => text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(int.Parse).ToArray();

                long[] sell = Attribute(property?["sell"], "price").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(long.Parse).ToArray();
                if (sell.Length == 1) sell = Enumerable.Repeat(sell[0], 6).ToArray();
                // Compared at every rarity, a missing entry as 0 (Shop.ListPrice).
                string Rarities(long[] prices) => string.Join(",", Enumerable.Range(0, Math.Max(6, prices.Length)).Select(index => index < prices.Length ? prices[index] : 0));
                Check("sell prices", Rarities(sell), Rarities(item.Property.SellPrices));
                Check("custom sell prices", "", string.Join(",", item.Property.CustomSellPrices.Where(price => price > 0)));
                // A pack row of BlackMarketOnly or BindPet keeps its type (PlayedItemValues.Take): the client's rule has
                // no meaning for 6 and 7, so the ingested row is the pack's there.
                var clientTransfer = (TransferType) Global(limit, "transferType", "globalTransferType", 0);
                Check("transfer type", (item.Limit.TransferType is TransferType.BlackMarketOnly or TransferType.BindPet ? item.Limit.TransferType : clientTransfer).ToString(),
                    item.Limit.TransferType.ToString());
                Check("enable break", (Int(limit, "enableBreak", 0) != 0).ToString(), item.Limit.EnableBreak.ToString());
                Check("gear score", Int(property, "gearScore", 0).ToString(), item.Property.GearScore.ToString());
                Check("repack count", Global(property, "rePackingLimitCount", "globalRePackingLimitCount", 0).ToString(), item.Property.RepackCount.ToString());
                Check("repack consume count", Global(property, "rePackingItemConsumeCount", "globalRePackingItemConsumeCount", 0).ToString(),
                    item.Property.RepackConsumeCount.ToString());
                Check("socket id", ItemSocketRules.SocketId(Int(property, "socketDataId", 0), Int(property, "skinType", 0), skinSocket).ToString(),
                    item.Property.SocketId.ToString());
                Check("level limit", Int(limit, "levelLimit", 1).ToString(), item.Limit.Level.ToString());
                Check("category", Attribute(property, "category"), item.Property.Category);
                Check("slot max", Math.Min(Int(property, "slotMax", 1), 99999).ToString(), item.Property.SlotMax.ToString());
                Check("remake disable", Flag(property, "remakeDisable").ToString(), item.Property.RemakeDisable.ToString());
                Check("shop sell", Flag(limit, "shopSell").ToString(), item.Limit.ShopSell.ToString());
                Check("gender", ((Gender) Int(limit, "genderLimit", 2)).ToString(), item.Limit.Gender.ToString());
                Check("job limits", string.Join(",", Ints(Attribute(limit, "jobLimit"))), string.Join(",", item.Limit.JobLimits.Select(job => (int) job)));
                Check("disabled job limits", string.Join(",", Ints(Attribute(limit, "disableJobLimit"))),
                    string.Join(",", item.Limit.DisableJobLimits?.Select(job => (int) job) ?? []));
                // No recommended job is the server's [None] (the pack's "0") or an empty list.
                string Recommends(IEnumerable<int> jobs) => string.Join(",", jobs) is "" or "0" ? "none" : string.Join(",", jobs);
                Check("recommended jobs", Recommends(Ints(Attribute(limit, "recommendJobs"))), Recommends(item.Limit.JobRecommends.Select(job => (int) job)));

                void Check(string field, string expected, string actual) {
                    if (expected != actual) {
                        (wrong.TryGetValue(field, out List<string>? rows) ? rows : wrong[field] = []).Add($"{item.Id}: {actual}, the client reads {expected}");
                    }
                }
            }
            TestContext.Progress.WriteLine($"played items checked {checkedItems}; differ: "
                + (wrong.Count == 0 ? "none" : string.Join("; ", wrong.Select(field => $"{field.Key} {field.Value.Count} ({string.Join(" | ", field.Value.Take(3))})"))));
            Dictionary<int, ItemMetadata> byId = items.Results.ToDictionary(item => item.Id);
            Assert.Multiple(() => {
                Assert.That(checkedItems, Is.GreaterThan(30000));
                Assert.That(wrong, Is.Empty, string.Join("\n", wrong.Select(field => $"{field.Key}: {field.Value.Count}, " + string.Join("; ", field.Value.Take(5)))));
                if (locale == "KR") {
                    // The cases the pack and the client disagree on: a single client price at every rarity, and the
                    // played row's recommended jobs (none for 30000145, which the pack routes to four jobs: every job now, [None]).
                    Assert.That(byId[40210106].Property.SellPrices, Is.EqualTo(new long[] { 1, 1, 1, 1, 1, 1 }));
                    Assert.That(byId[36000120].Property.SellPrices, Is.EqualTo(Enumerable.Repeat(20000L, 6).ToArray()));
                    Assert.That(byId[30000145].Limit.JobRecommends, Is.EqualTo(new[] { JobCode.None }));
                    Assert.That(byId[15400274].Limit.JobRecommends, Is.EqualTo(new[] { JobCode.RuneBlader }));
                    Assert.That(byId[15500514].Limit.JobRecommends, Is.EqualTo(new[] { JobCode.Striker }));
                    Assert.That((byId[13100034].Limit.TransferType, byId[13100034].Property.GearScore), Is.EqualTo((TransferType.BindOnTrade, 42)));
                    // The pack's BlackMarketOnly and BindPet stay where the client has another type (Tradable, BindOnEquip).
                    Assert.That(byId[31000163].Limit.TransferType, Is.EqualTo(TransferType.BlackMarketOnly));
                    Assert.That(byId[61000168].Limit.TransferType, Is.EqualTo(TransferType.BindPet));
                }
            });
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }

    // A price and a level limit changed in the data folder's file of one item: that item has them, its other values are the
    // played client's, and no other item's row is another than without the change.
    [Test]
    public void AnItemChangedByAServerPack_KeepsTheChange() {
        const int Id = 13100034;
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d")) || string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath)) {
            Assert.Ignore("MS2_DATA_FOLDER and MS2_PLAYED_CLIENT_XML are not set to the packs");
        }
        using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        using var played = new M2dReader(playedPath!);
        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        string temp = Directory.CreateTempSubdirectory("ms2-pack-item-values-").FullName;
        try {
            Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
            Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
            Filter.Load(reader, locale, env);
            FeatureLevels.Apply();
            FeatureLocaleFilter.Features = FeatureLevels.PlayedEnabled(played, locale, env, out _)!;
            PackTables.Load(reader, locale);

            PackFileEntry file = PackItems.Files(reader.Files)[Id];
            XmlDocument item = reader.GetXmlDocument(file);
            string stock = Write("stock");
            foreach (XmlElement environment in item.DocumentElement!.SelectNodes("environment")!.OfType<XmlElement>()) {
                (environment["property"]!["sell"] as XmlElement)?.SetAttribute("price", "1234567");
                environment["limit"]?.SetAttribute("levelLimit", "3");
            }
            string changed = Write("changed");
            var problems = new List<string>();
            PackItemChanges? changes = PackItemChanges.Read(changed, name => name == UnchangedPack.DataOption ? Path.GetDirectoryName(stock) : null, problems);
            Assert.That((problems.Count, changes?.Count), Is.EqualTo((0, 1)));

            Dictionary<int, string> before = Rows(null), after = Rows(changes);
            Assert.That(before.Count, Is.GreaterThan(30000));
            Assert.That(after.Count, Is.EqualTo(before.Count));
            Assert.That(after.Where(row => before[row.Key] != row.Value).Select(row => row.Key), Is.EqualTo(new[] { Id }));
            var was = System.Text.Json.JsonSerializer.Deserialize<ItemMetadata>(before[Id])!;
            var now = System.Text.Json.JsonSerializer.Deserialize<ItemMetadata>(after[Id])!;
            Assert.That(now.Property.SellPrices, Is.EqualTo(Enumerable.Repeat(1234567L, 6).ToArray()));
            Assert.That(now.Limit.Level, Is.EqualTo(3));
            Assert.That(System.Text.Json.JsonSerializer.Serialize(now with {
                Property = now.Property with { SellPrices = was.Property.SellPrices }, Limit = now.Limit with { Level = was.Limit.Level },
            }), Is.EqualTo(System.Text.Json.JsonSerializer.Serialize(was)));

            string Write(string folder) {
                string path = Path.Combine(temp, folder + ".xml"), pack = Path.Combine(temp, folder, "Xml.m2d");
                Directory.CreateDirectory(Path.GetDirectoryName(pack)!);
                item.Save(path);
                PlayedClientOverlay.Create(new Dictionary<string, string> { [file.Name] = path }, pack);
                return pack;
            }
            Dictionary<int, string> Rows(PackItemChanges? pack) {
                var items = new ItemMapper(reader, "en", false, played) { PackChanges = pack };
                items.Process();
                return items.Results.ToDictionary(row => row.Id, row => System.Text.Json.JsonSerializer.Serialize(row));
            }
        } finally {
            FeatureLocaleFilter.Features = features;
            Directory.Delete(temp, true);
        }
    }
}
