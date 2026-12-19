using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Helpers;

// The values the played client reads for an item both it and the data pack have, taken over the pack's row: the
// client shows and checks its own row, and the pack (a development pack) holds older values for some items (sell
// prices, transfer types, sockets, job limits). Each is read by the client's item loader and used by the server:
// - sell prices: <property><sell price> (ItemProperty::Load, itemdatastruct.cpp:1134). The client reads no
//   priceCustom; a list of one price is that price at every rarity (ItemProperty::GetSellPrice, :1265; the
//   played reader repeats it, PlayedItemData). Server: Shop.SellPrice, the onyx of ItemDismantleHandler;
// - transfer type: transferType, or globalTransferType under the GlobalTransferType feature (ItemLimit::Load,
//   :574-577), the same numbering as TransferType. Server: Item.TransferFlagOf at creation, the equip, pickup,
//   trade, black market and fitting checks. A pack row of BlackMarketOnly (6) or BindPet (7) keeps its type: the
//   client's own rule has no meaning for them (CItemTransfer::ComputeRule gives both 0, itemsocketsystemutil.cpp:
//   3097-3124), while the server lists 6 on the black market and binds 7 at a pet summon, enchant or reroll;
// - enableBreak (:579): ItemDismantleHandler; gearScore (:1137): StatsManager; rePackingLimitCount and
//   rePackingItemConsumeCount, or their global ones under the feature (:1140-1145): ItemRepackHandler;
//   socketDataId (:1157): ItemStatsCalculator.CreateSockets at creation; levelLimit (:573): enchant, shop and
//   use checks; category (:1129): the meret market tab; shopSell (:578): ShopManager's sell check (ShopRules.CanSell);
//   slotMax (:1123, at most 99999): the stack size of every storage; remakeDisable (:1132): the option change checks;
// - genderLimit (:572), jobLimit (:585), disableJobLimit and recommendJobs (:587): equip and use checks, the
//   drops' and quest rewards' job routing (QuestRules.IsRewardForJob).
// The client's row is the item built from its played environment, as an item only the client has.
public static class PlayedItemValues {
    public sealed class Counts {
        public int Items, SellPrices, CustomSellPricesCleared, EffectiveSellPrices, TransferType, EnableBreak, GearScore,
            RepackCount, RepackConsumeCount, SocketId, Level, Category, Gender, JobLimits, DisableJobLimits, JobRecommends, ShopSell, SlotMax,
            RemakeDisable, TransferTypeKept;
    }

    public static ItemMetadata Take(ItemMetadata pack, ItemMetadata client, Counts counts) {
        counts.Items++;
        ItemMetadataProperty packProperty = pack.Property;
        ItemMetadataProperty clientProperty = client.Property;
        ItemMetadataLimit packLimit = pack.Limit;
        ItemMetadataLimit clientLimit = client.Limit;
        ItemMetadata taken = pack with {
            Property = packProperty with {
                SellPrices = Prices(packProperty.SellPrices, clientProperty.SellPrices),
                // The client has no priceCustom: a pack's custom price above 0 would replace the client's price.
                CustomSellPrices = packProperty.CustomSellPrices.Any(price => price > 0) ? [] : packProperty.CustomSellPrices,
                GearScore = clientProperty.GearScore,
                RepackCount = clientProperty.RepackCount,
                RepackConsumeCount = clientProperty.RepackConsumeCount,
                SocketId = clientProperty.SocketId,
                Category = clientProperty.Category,
                SlotMax = clientProperty.SlotMax,
                RemakeDisable = clientProperty.RemakeDisable,
            },
            Limit = packLimit with {
                Level = clientLimit.Level,
                TransferType = packLimit.TransferType is TransferType.BlackMarketOnly or TransferType.BindPet ? packLimit.TransferType : clientLimit.TransferType,
                EnableBreak = clientLimit.EnableBreak,
                ShopSell = clientLimit.ShopSell,
                Gender = clientLimit.Gender,
                JobLimits = Values(packLimit.JobLimits, clientLimit.JobLimits),
                DisableJobLimits = clientLimit.DisableJobLimits == null || packLimit.DisableJobLimits == null
                    ? clientLimit.DisableJobLimits
                    : Values(packLimit.DisableJobLimits, clientLimit.DisableJobLimits),
                JobRecommends = Recommends(packLimit.JobRecommends, clientLimit.JobRecommends),
            },
        };
        ItemMetadataProperty takenProperty = taken.Property;
        ItemMetadataLimit takenLimit = taken.Limit;
        if (takenProperty.SellPrices != packProperty.SellPrices) counts.SellPrices++;
        if (takenProperty.CustomSellPrices != packProperty.CustomSellPrices) counts.CustomSellPricesCleared++;
        for (int rarity = 1; rarity <= 6; rarity++) {
            if (ListPrice(pack, rarity) != ListPrice(taken, rarity)) {
                counts.EffectiveSellPrices++;
                break;
            }
        }
        if (takenProperty.GearScore != packProperty.GearScore) counts.GearScore++;
        if (takenProperty.RepackCount != packProperty.RepackCount) counts.RepackCount++;
        if (takenProperty.RepackConsumeCount != packProperty.RepackConsumeCount) counts.RepackConsumeCount++;
        if (takenProperty.SocketId != packProperty.SocketId) counts.SocketId++;
        if (takenProperty.Category != packProperty.Category) counts.Category++;
        if (takenProperty.SlotMax != packProperty.SlotMax) counts.SlotMax++;
        if (takenProperty.RemakeDisable != packProperty.RemakeDisable) counts.RemakeDisable++;
        if (takenLimit.ShopSell != packLimit.ShopSell) counts.ShopSell++;
        if (takenLimit.Level != packLimit.Level) counts.Level++;
        if (takenLimit.TransferType != packLimit.TransferType) counts.TransferType++;
        else if (clientLimit.TransferType != packLimit.TransferType) counts.TransferTypeKept++;
        if (takenLimit.EnableBreak != packLimit.EnableBreak) counts.EnableBreak++;
        if (takenLimit.Gender != packLimit.Gender) counts.Gender++;
        if (takenLimit.JobLimits != packLimit.JobLimits) counts.JobLimits++;
        if (takenLimit.DisableJobLimits != packLimit.DisableJobLimits) counts.DisableJobLimits++;
        if (takenLimit.JobRecommends != packLimit.JobRecommends) counts.JobRecommends++;
        return taken == pack ? pack : taken;
    }

    // The price Shop.SellPrice starts from: priceCustom where it is above 0, else price (Shop.ListPrice).
    public static long ListPrice(ItemMetadata metadata, int rarity) {
        long[] custom = metadata.Property.CustomSellPrices;
        long[] prices = metadata.Property.SellPrices;
        if (rarity <= custom.Length && custom[rarity - 1] > 0) {
            return custom[rarity - 1];
        }
        return rarity <= prices.Length ? prices[rarity - 1] : 0;
    }

    // The client's list, or the pack's when both hold the same values in the same order; records compare arrays by
    // reference, so the same values keep the pack's array and the count only names real changes.
    private static T[] Values<T>(T[] pack, T[] client) => pack.SequenceEqual(client) ? pack : client;

    // The client's prices, or the pack's when they are the same at every rarity: a missing entry is 0, as
    // Shop.ListPrice reads a rarity past the list (the pack writes six zeros where the client writes no price).
    private static long[] Prices(long[] pack, long[] client) {
        for (int index = 0; index < Math.Max(pack.Length, client.Length); index++) {
            if ((index < pack.Length ? pack[index] : 0) != (index < client.Length ? client[index] : 0)) {
                return client;
            }
        }
        return pack;
    }

    // The client's recommended jobs. An item the client recommends no job for keeps the server's way of writing
    // that, [None] (the pack's recommendJobs="0"; ItemDropManager.IsRecommendedInSelectBox, QuestRules.IsRewardForJob
    // and the smart drops' JobWeight read it as every job), or the pack's empty list where it has one.
    private static JobCode[] Recommends(JobCode[] pack, JobCode[] client) {
        if (client.Length == 0 || client is [JobCode.None]) {
            return pack is [] or [JobCode.None] ? pack : [JobCode.None];
        }
        return Values(pack, client);
    }
}
