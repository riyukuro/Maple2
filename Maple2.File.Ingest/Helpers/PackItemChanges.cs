using System.Xml;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Helpers;

// The item files of the data folder that a server pack changed or added, beside the game's own (UnchangedPack). With a
// played client its rows' values go before the data folder's (PlayedItemValues, ClientItemBoxes), which is right for the
// game's own data, and would undo every price or limit that an owner sets there. So a value that the pack changed stays.
public sealed class PackItemChanges {
    private const string ItemFiles = "item/";

    public sealed record Change(XmlElement? Stock, XmlElement Now);

    private readonly SortedDictionary<int, Change> changes = [];
    public int Count => changes.Count;

    private PackItemChanges() { }

    // Null when no item file is another than the game's. With problems nothing may be imported.
    public static PackItemChanges? Read(string dataXml, Func<string, string?> setting, List<string> problems) {
        if (UnchangedPack.OfData(dataXml, "item", [ItemFiles], setting, problems) is not { } stock) {
            return null;
        }
        using var now = new M2dReader(dataXml);
        using var before = new M2dReader(stock);
        List<PackFileEntry> files = UnchangedPack.Changed(now, dataXml, before, stock, ItemFiles, []);
        if (files.Count == 0) {
            return null;
        }
        Dictionary<int, PackFileEntry> own = PackItems.Files(files), old = PackItems.Files(before.Files);
        var found = new PackItemChanges();
        foreach ((int id, PackFileEntry file) in own) {
            try {
                found.changes.Add(id, new Change(old.TryGetValue(id, out PackFileEntry? stockFile) ? before.GetXmlDocument(stockFile).DocumentElement : null,
                    now.GetXmlDocument(file).DocumentElement!));
            } catch (XmlException ex) {
                problems.Add($"{file.Name}: no XML: {ex.Message}");
            }
        }
        return found;
    }

    public Change? Of(int id) => changes.GetValueOrDefault(id);

    // All that the kept values go by.
    public IEnumerable<string> Lines() => changes.Select(change => $"{change.Key}\n{change.Value.Stock?.OuterXml}\n{change.Value.Now.OuterXml}");

    // taken: the row with the played client's values. stock, now: the items of the game's file and of the changed one,
    // both read like the played client's row, so that they differ only in what was changed. For an item the game does not
    // have, stock is the played client's row.
    public static ItemMetadata Keep(ItemMetadata taken, ItemMetadata stock, ItemMetadata now) {
        ItemMetadataProperty property = taken.Property, oldProperty = stock.Property, newProperty = now.Property;
        ItemMetadataLimit limit = taken.Limit, oldLimit = stock.Limit, newLimit = now.Limit;
        bool prices = !SamePrices(oldProperty.SellPrices, newProperty.SellPrices),
            custom = !SamePrices(oldProperty.CustomSellPrices, newProperty.CustomSellPrices);
        ItemMetadata kept = taken with {
            Life = Value(taken.Life, stock.Life, now.Life),
            Property = property with {
                SellPrices = prices ? newProperty.SellPrices : property.SellPrices,
                CustomSellPrices = custom ? newProperty.CustomSellPrices : property.CustomSellPrices,
                GearScore = Value(property.GearScore, oldProperty.GearScore, newProperty.GearScore),
                RepackCount = Value(property.RepackCount, oldProperty.RepackCount, newProperty.RepackCount),
                RepackConsumeCount = Value(property.RepackConsumeCount, oldProperty.RepackConsumeCount, newProperty.RepackConsumeCount),
                RepackScrollIds = Values(property.RepackScrollIds, oldProperty.RepackScrollIds, newProperty.RepackScrollIds)!,
                TradableCountDeduction = Value(property.TradableCountDeduction, oldProperty.TradableCountDeduction, newProperty.TradableCountDeduction),
                SocketId = Value(property.SocketId, oldProperty.SocketId, newProperty.SocketId),
                Category = Value(property.Category, oldProperty.Category, newProperty.Category),
                SlotMax = Value(property.SlotMax, oldProperty.SlotMax, newProperty.SlotMax),
                RemakeDisable = Value(property.RemakeDisable, oldProperty.RemakeDisable, newProperty.RemakeDisable),
            },
            Limit = limit with {
                Level = Value(limit.Level, oldLimit.Level, newLimit.Level),
                TransferType = Value(limit.TransferType, oldLimit.TransferType, newLimit.TransferType),
                EnableBreak = Value(limit.EnableBreak, oldLimit.EnableBreak, newLimit.EnableBreak),
                ShopSell = Value(limit.ShopSell, oldLimit.ShopSell, newLimit.ShopSell),
                Gender = Value(limit.Gender, oldLimit.Gender, newLimit.Gender),
                JobLimits = Values(limit.JobLimits, oldLimit.JobLimits, newLimit.JobLimits)!,
                DisableJobLimits = Values(limit.DisableJobLimits, oldLimit.DisableJobLimits, newLimit.DisableJobLimits),
                JobRecommends = Values(limit.JobRecommends, oldLimit.JobRecommends, newLimit.JobRecommends)!,
            },
        };
        // No recommended job is written as the data folder writes it (PlayedItemValues.Take).
        if (kept.Limit.JobRecommends is [] && !Same(oldLimit.JobRecommends, newLimit.JobRecommends)) {
            kept = kept with { Limit = kept.Limit with { JobRecommends = [JobCode.None] } };
        }
        return kept == taken ? taken : kept;
    }

    private static T Value<T>(T taken, T stock, T now) => EqualityComparer<T>.Default.Equals(stock, now) ? taken : now;
    private static T[]? Values<T>(T[]? taken, T[]? stock, T[]? now) => Same(stock, now) ? taken : now;
    // A price left out is 0, as Shop.ListPrice reads it.
    private static bool SamePrices(long[] a, long[] b) =>
        Enumerable.Range(0, Math.Max(a.Length, b.Length)).All(index => a.ElementAtOrDefault(index) == b.ElementAtOrDefault(index));
    private static bool Same<T>(T[]? a, T[]? b) => (a ?? []).AsSpan().SequenceEqual(b ?? [], EqualityComparer<T>.Default);
}
