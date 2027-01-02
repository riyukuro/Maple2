using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using M2dXmlGenerator;
using Maple2.Database.Extensions;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.ItemValues;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Tools;
using System.Text.Json;
using DbGemstone = Maple2.Database.Model.ItemGemstone;
using DbSocket = Maple2.Database.Model.ItemSocket;
using DbTransfer = Maple2.Database.Model.ItemTransfer;

namespace Maple2.Server.Tests.Ingest;

// What the saved-item migration (ItemValuesPlan) does with the real item rows: the rows before the played client's
// values were taken (ItemMapper.PlayedValues off) against the rows after. With the played client (KR) the rule changes
// of the data and of bind-on-equip and bind-on-trade, the changed socket ids, the lowered slot maxes and the narrowed
// job limits; without one (NA) the rows are the same, and only bind-on-equip and bind-on-trade copies change; for the
// global client, whose own rule the server follows, only black-market-only copies below their trade rarity. Every copy made at rarity 1-6 with the old rule's values is taken to the values the new rule makes. Needs MS2_DATA_FOLDER
// (with Xml.m2d), and MS2_PLAYED_CLIENT_XML for KR: the test calls Assert.Ignore without them, so CI runs none of it.
[NonParallelizable]
public class ItemValuesDataTests {
    private static readonly int[] Barbaric = [
        11300795, 11300822, 11300833, 11300878, 11400689, 11400713, 11400724, 11400759, 11500602, 11500624,
        11500635, 11500666, 11600717, 11600741, 11600752, 11600790, 11700771, 11700795, 11700806, 11700868,
    ];

    [Test]
    public void SavedCopies_TakeTheNewRows() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        bool hasPlayed = !string.IsNullOrEmpty(playedPath) && System.IO.File.Exists(playedPath);
        if (locale == "KR" && !hasPlayed) {
            Assert.Ignore("MS2_PLAYED_CLIENT_XML is not set to the played client's Xml.m2d");
        }
        using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        using M2dReader? played = hasPlayed ? new M2dReader(playedPath!) : null;
        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            // The filter the ingest sets (Program.cs): the pack's feature table, then the played client's.
            Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
            Filter.Load(reader, locale, env);
            FeatureLevels.Apply();
            if (played != null) {
                Dictionary<string, int>? playedFeatures = FeatureLevels.PlayedEnabled(played, locale, env, out int level);
                Assert.That(playedFeatures != null && level > 0, Is.True, $"the played client has no {env} level for {locale}");
                FeatureLocaleFilter.Features = playedFeatures!;
            }
            PackTables.Load(reader, locale);

            Dictionary<int, ItemValueRow> Rows(bool playedValues) {
                var mapper = new ItemMapper(reader, "en", false, played) { PlayedValues = playedValues };
                mapper.Process();
                return mapper.Results.ToDictionary(item => item.Id, item => new ItemValueRow(item.Property, item.Limit));
            }
            Dictionary<int, ItemValueRow> old = Rows(false);
            Dictionary<int, ItemValueRow> now = Rows(true);
            ItemSocketTable sockets = new TableMapper(reader, "en", played, null, locale).ParseItemSocketTable();
            Assert.That(now.Keys, Is.EquivalentTo(old.Keys));

            // The rows item-values plan counts as differing (the snapshot's property and limit text against the data's).
            string Text(ItemValueRow row) => JsonSerializer.Serialize(row.Property, PropertyBuilderExtensions.Options) + "\t"
                + JsonSerializer.Serialize(row.Limit, PropertyBuilderExtensions.Options);
            int rowsDiffer = now.Keys.Count(id => Text(old[id]) != Text(now[id]));
            TestContext.Out.WriteLine($"{locale}: {rowsDiffer} item rows differ in property or limit");
            Assert.That(rowsDiffer, hasPlayed ? Is.GreaterThan(0) : Is.Zero);
            int[] ruleChanged = now.Keys.Where(id => ItemValuesPlan.TransferRuleChanged(id, old[id], now[id])).Order().ToArray();
            int[] bindRule = ruleChanged.Where(id => old[id].Limit.TransferType == now[id].Limit.TransferType
                && old[id].Property.TradableCount == now[id].Property.TradableCount && old[id].Limit.TradeMaxRarity == now[id].Limit.TradeMaxRarity).ToArray();
            int[] bindTypes = now.Keys.Where(id => now[id].Limit.TransferType is TransferType.BindOnEquip or TransferType.BindOnTrade).ToArray();
            int[] socketIds = now.Keys.Where(id => old[id].Property.SocketId != now[id].Property.SocketId).Order().ToArray();
            int[] slotMax = now.Keys.Where(id => now[id].Property.SlotMax < old[id].Property.SlotMax).Order().ToArray();
            int[] jobLimit = now.Keys.Where(id => Enum.GetValues<JobCode>().Any(job =>
                ItemValuesPlan.JobAllowed(old[id].Limit, job) && !ItemValuesPlan.JobAllowed(now[id].Limit, job))).Order().ToArray();

            // One unbound copy of every item at every rarity, as the old rule made it.
            var copies = new List<StoredItem>();
            long uid = 0;
            foreach ((int id, ItemValueRow row) in old) {
                for (int rarity = 1; rarity <= 6; rarity++) {
                    (TransferFlag flag, int trades) = ItemValuesPlan.OldTransferOf(row, rarity);
                    string transfer = JsonSerializer.Serialize(new DbTransfer(flag, trades, 0, null), PropertyBuilderExtensions.Options);
                    ItemValuesPlan.SocketShape shape = ItemValuesPlan.SocketShapeOf(id, row, rarity, sockets);
                    string? socket = shape.Random || shape.None ? null
                        : JsonSerializer.Serialize(new DbSocket(shape.MaxSlots, new DbGemstone[shape.OpenSlots]), PropertyBuilderExtensions.Options);
                    copies.Add(new StoredItem(++uid, id, 1, rarity, ItemGroup.Default, 1, transfer, socket, null,
                        GlamorForges: row.Limit.GlamorForgeCount));
                }
            }
            ItemValuesPlan.Result plan = ItemValuesPlan.Build(old, now, sockets, copies, new Dictionary<long, Job>(), false);
            ItemValuesPlan.Result withSockets = ItemValuesPlan.Build(old, now, sockets, copies, new Dictionary<long, Job>(), true);
            // The items the played extraction table gives a glamour forge count they had none of: every copy as the old
            // row made it (0) takes the new count.
            Dictionary<int, int> gained = ItemValuesPlan.GainedGlamorForges(old, now);
            List<GlamorChange> glamor = ItemValuesPlan.GlamorChanges(old, now, copies);
            TestContext.Out.WriteLine($"{locale}: glamour forge count gained by {gained.Count} items ({string.Join(", ", gained.Keys.Order().Take(4))}), "
                + $"{glamor.Count} copies take it");
            TestContext.Out.WriteLine($"{locale}: {now.Count} items; transfer rule changed {ruleChanged.Length} (bind-on-equip/trade code only {bindRule.Length}, "
                + $"rows of type 3/5 {bindTypes.Length}); socket id changed {socketIds.Length}; slot max lowered {slotMax.Length} ({string.Join(",", slotMax)}); "
                + $"job limit narrowed {jobLimit.Length}; copies {copies.Count}: changed {plan.Changes.Count}, left {plan.Left.Count}; "
                + $"with sockets changed {withSockets.Changes.Count} (sockets {withSockets.Changes.Count(change => change.SocketChanged)}), "
                + $"left {string.Join(", ", withSockets.Left.GroupBy(left => left.Reason).Select(group => $"{group.Key} {group.Count()}"))}; "
                + $"logged only {string.Join(", ", withSockets.Logged.GroupBy(logged => logged.Reason).Select(group => $"{group.Key} {group.Count()}"))}");

            Assert.Multiple(() => {
                // Every copy as the old rule made it takes the new rule's values; no copy of an unchanged rule is looked at.
                foreach (ItemChange change in plan.Changes) {
                    Assert.That((change.NewFlag, change.NewTrades), Is.EqualTo(ItemValuesPlan.NewTransferOf(change.Item.ItemId, now[change.Item.ItemId], change.Item.Rarity)));
                    Assert.That(change.SocketChanged, Is.False);
                }
                Assert.That(plan.Left, Is.Empty);
                Assert.That(plan.Changes.Select(change => change.Item.ItemId).Distinct().Order(), Is.EqualTo(ruleChanged));
                // With --sockets every copy as the old row made its sockets gets the new row's; the copies of random
                // sockets (an earring, necklace or ring without a socket id) are left.
                foreach (ItemChange change in withSockets.Changes.Where(change => change.SocketChanged)) {
                    ItemValuesPlan.SocketShape shape = ItemValuesPlan.SocketShapeOf(change.Item.ItemId, now[change.Item.ItemId], change.Item.Rarity, sockets);
                    Assert.That(ItemValuesPlan.AsMade(change.NewSocket, shape), Is.True, $"{change.Item.ItemId}: {change.NewSocket}");
                }
                Assert.That(withSockets.Left.Select(left => left.Reason).Distinct(), Is.SubsetOf(new[] { ItemValuesPlan.SocketRandom }));
                Assert.That(glamor.Select(change => (change.Item.ItemId, change.NewCount)).Distinct().Order(), Is.EqualTo(gained.Select(entry => (entry.Key, entry.Value)).Order()));
                Assert.That(glamor, Has.Count.EqualTo(gained.Count * 6));
                if (!hasPlayed) {
                    Assert.That(gained, Is.Empty);
                    // No played client: the rows are the same; the copies that change are the bind-on-equip and
                    // bind-on-trade ones, the tradable ones at or past their trade rarity and the untradeable ones
                    // with trades in their data. The global client's rule (CItemTransfer::ComputeRule,
                    // commonfiles/itemsocketsystemutil.cpp:3473) splits whatever can be traded below its trade rarity,
                    // black-market-only items too; the old rule let those only be traded.
                    Assert.That(ruleChanged, Is.EqualTo(bindRule));
                    if (ClientVersion.IsGms2) {
                        Assert.That(ruleChanged, Is.Not.Empty);
                        Assert.That(ruleChanged.Select(id => now[id].Limit.TransferType), Is.All.EqualTo(TransferType.BlackMarketOnly));
                        Assert.That(plan.Changes.Where(change => change.Item.Rarity >= now[change.Item.ItemId].Limit.TradeMaxRarity), Is.Empty);
                        Assert.That(plan.Changes.Select(change => (ItemValuesPlan.OldTransferOf(old[change.Item.ItemId], change.Item.Rarity).Item1, change.NewFlag)),
                            Is.All.EqualTo((TransferFlag.Trade, TransferFlag.Trade | TransferFlag.Split)));
                    } else {
                        Assert.That(ruleChanged.All(id => bindTypes.Contains(id) || now[id].Limit.TransferType is TransferType.Tradable or TransferType.Untradeable), Is.True);
                    }
                    Assert.That(socketIds.Concat(slotMax).Concat(jobLimit), Is.Empty);
                    Assert.That(withSockets.Changes.Count, Is.EqualTo(plan.Changes.Count));
                } else {
                    Assert.That(ruleChanged.Length, Is.GreaterThan(bindRule.Length));
                    Assert.That(socketIds, Has.Length.EqualTo(493));
                    Assert.That(withSockets.Changes.Count(change => change.SocketChanged), Is.GreaterThan(0));
                    Assert.That(slotMax, Is.SupersetOf(new[] { 20001091, 20001092, 20001093, 20001094, 20001095 }));
                    Assert.That(slotMax.Where(id => id is >= 20001091 and <= 20001095).Select(id => (old[id].Property.SlotMax, now[id].Property.SlotMax)),
                        Is.All.EqualTo((9999, 1)));
                    Assert.That(jobLimit, Is.SupersetOf(Barbaric));
                    Assert.That(Barbaric.Select(id => now[id].Limit.JobLimits), Is.All.EqualTo(new[] { JobCode.Knight }));
                    // KR: 1988 items gain a count of 1 (11200072); 11200056 loses its count and is left.
                    Assert.That(gained, Has.Count.EqualTo(1988));
                    Assert.That(gained.Values.Distinct(), Is.EqualTo(new[] { 1 }));
                    Assert.That(gained[11200072], Is.EqualTo(1));
                    Assert.That(gained.ContainsKey(11200056), Is.False);
                    Assert.That((old[11200056].Limit.GlamorForgeCount, now[11200056].Limit.GlamorForgeCount), Is.EqualTo((1, 0)));
                }
            });
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }
}
