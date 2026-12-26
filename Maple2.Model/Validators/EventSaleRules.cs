using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Tools;

namespace Maple2.Model.Validators;

// The prices the sale events of the event list change. The client shows the lowered price from the same event, so
// the server has to charge the same number.
public static class EventSaleRules {
    public const int FullRate = 10000;

    // Of several running events the one that started last, the one with the higher id of two that start together: the
    // order in which a channel sends its events to a client.
    public static GameEvent? LastStarted(IEnumerable<GameEvent> events) =>
        events.OrderBy(gameEvent => gameEvent.Metadata.StartTime).ThenBy(gameEvent => gameEvent.Id).LastOrDefault();

    // The event types the client keeps one plain value for: the event that starts last sets it, and the end of any of
    // them clears it. For the first three both clients do (commonfiles/gameevent.cpp:3202-3594); for the others only the
    // global one does (its CGameRule, constructor 0x1402f9470), where the Korean client keeps one per event id and reads
    // the highest (the black market fee is one value in both, BlackMarketFeeRate). GameServer.TellOneValue keeps the
    // online global clients at the last started.
    public static bool KeepsLast(GameEventType type, bool global) => type switch {
        GameEventType.GuildSkillSale or GameEventType.GuildPersonalSkillSale or GameEventType.MasteryReduce => true,
        GameEventType.AdventureLevelBonusExpRate or GameEventType.SaleUgcDesign or GameEventType.PetMastery
            or GameEventType.PetBattleExp or GameEventType.PetComposeSale or GameEventType.SalePetCrystal or GameEventType.SaleChat or GameEventType.SaleEnchant
            or GameEventType.BlackMarketFeeDiscount or GameEventType.UGCMapContractSale or GameEventType.UGCMapExtensionSale => global,
        _ => false,
    };

    // The rate that counts of the running events of one EventRate type, as the client of this server shows it.
    public static int RunningRate(IEnumerable<GameEvent> events) => RunningRate(events, ClientVersion.IsGms2);

    // The highest is the client's Unk_GameRuleRateMap::Recompute (gamerule.h:85; CGameRule::GetSaleGemStoneUpgradeRate and
    // GetPetComposeSaleRate read entry 0); 0 when none runs.
    public static int RunningRate(IEnumerable<GameEvent> events, bool global) {
        GameEvent? last = null;
        int highest = 0;
        foreach (GameEvent gameEvent in events) {
            if (last == null || (gameEvent.Metadata.StartTime, gameEvent.Id).CompareTo((last.Metadata.StartTime, last.Id)) > 0) {
                last = gameEvent;
            }
            if (gameEvent.Metadata.Data is EventRate eventRate && eventRate.Rate > highest) {
                highest = eventRate.Rate;
            }
        }
        if (last == null || !KeepsLast(last.Metadata.Type, global)) {
            return highest;
        }
        return last.Metadata.Data is EventRate { Rate: > 0 } lastRate ? lastRate.Rate : 0;
    }

    // Whether a running ShutdownSkillItem event lists the item (MyPC::FUN_141525580, client/ms2/mypc.cpp:2507). The
    // client counts the events per id (CShutdownEventKeyCountMap::SetShutdown and ResetShutdown,
    // placeholder/cshutdownevent.h:30), so an item stays stopped while any running event lists it.
    public static bool SkillItemShutdown(IEnumerable<GameEvent> events, int itemId) {
        foreach (GameEvent gameEvent in events) {
            if (gameEvent.Metadata.Data is ShutdownSkillItem shutdown && Array.BinarySearch(shutdown.ItemIds, itemId) >= 0) {
                return true;
            }
        }
        return false;
    }

    // The running EnchantRate events' highest raise for a try that reaches the level (CGameRule::FUN_14047e370,
    // commonfiles/gamerule.cpp:2544), 0 when none runs.
    public static int EnchantRateRaise(IEnumerable<GameEvent> events, int level) {
        int rate = 0;
        foreach (GameEvent gameEvent in events) {
            if (gameEvent.Metadata.Data is EnchantRate enchantRate && enchantRate.EnchantLevel == level && enchantRate.Rate > rate) {
                rate = enchantRate.Rate;
            }
        }
        return rate;
    }

    // The Ophelia success rate an EnchantRate raise gives, as the client's dialog shows it: the base raised by the
    // percent, up to 100 (UIItemEnchantDialog::FormatEnchantRateText, uiitemenchantdialog.cpp:1913; the float 0.01).
    public static float EnchantSuccessWithEvent(int success, int raise) {
        if (raise <= 0) {
            return success;
        }
        float chance = (float) (success * (1.0 + 0.01f * (double) raise));
        return Math.Min(chance, 100f);
    }

    // The running RankDuelReward events' highest rate (server-only; chosen like the client's rate events), 0 when none.
    public static int RankDuelRewardRate(IEnumerable<GameEvent> events) {
        int rate = 0;
        foreach (GameEvent gameEvent in events) {
            if (gameEvent.Metadata.Data is RankDuelRewardRate eventRate && eventRate.Rate > rate) {
                rate = eventRate.Rate;
            }
        }
        return rate;
    }

    // The running MasteryReward events' rate for a mastery in a map: their rates add up
    // (CGameEventValueMasteryReward::GetRate, commonfiles/gameeventvalue.cpp:546), up to int.MaxValue.
    public static int MasteryRewardRate(IEnumerable<GameEvent> events, MasteryType type, int mapId) {
        long rate = 0;
        foreach (GameEvent gameEvent in events) {
            if (gameEvent.Metadata.Data is MasteryRewardEvent reward && reward.Type == (int) type
                && reward.Rates.TryGetValue(mapId, out int mapRate) && mapRate > 0) {
                rate += mapRate;
            }
        }
        return (int) Math.Min(rate, int.MaxValue);
    }

    // A mastery gain with the running MasteryReward events' share for the map, up to int.MaxValue.
    public static int MasteryWithEvent(int gain, IEnumerable<GameEvent> events, MasteryType type, int mapId) {
        if (gain <= 0) {
            return gain;
        }
        return (int) Math.Min(gain + EventBonus(gain, MasteryRewardRate(events, type, mapId)), int.MaxValue);
    }

    // The running PetMastery events' highest rate of each kind (GameEventPetMastery::OnStart sets the capture rate and
    // the other rate under the event's id; CGameRule reads the highest of each), 0 when none runs. The global client
    // keeps one pair, the last started event's.
    public static (int Capture, int Other) PetMasteryRates(IEnumerable<GameEvent> events) => PetMasteryRates(events, ClientVersion.IsGms2);

    public static (int Capture, int Other) PetMasteryRates(IEnumerable<GameEvent> events, bool global) {
        if (global) {
            return LastStarted(events)?.Metadata.Data is PetMastery last ? (Math.Max(last.CaptureRate, 0), Math.Max(last.OtherRate, 0)) : (0, 0);
        }
        int capture = 0;
        int other = 0;
        foreach (GameEvent gameEvent in events) {
            if (gameEvent.Metadata.Data is PetMastery petMastery) {
                capture = Math.Max(capture, petMastery.CaptureRate);
                other = Math.Max(other, petMastery.OtherRate);
            }
        }
        return (capture, other);
    }

    // A pet taming mastery gain with a PetMastery event rate: the gain plus gain * rate / 10000 as a float, truncated
    // (CGameRule::ApplyPetMasteryBonus for the capture rate and FUN_14047f260 for the other, commonfiles/gamerule.cpp:2731;
    // ScaleByRate), up to int.MaxValue.
    public static int PetMasteryWithEvent(int gain, int rate) {
        if (gain <= 0 || rate <= 0) {
            return gain;
        }
        float ratio = (float) (rate / 10000.0);
        long bonus = (long) ((uint) gain * (double) ratio + 1e-06);
        return (int) Math.Min(gain + bonus, int.MaxValue);
    }

    // The extra share an exp event adds to a gain: gain * rate / 10000, cut to 32 bits unsigned as the shared rule
    // (CGameRule::CalcAdventureLevelBonusExp, commonfiles/gamerule.cpp:612); 0 for no event or no gain. The prestige
    // exp event (AdventureLevelBonusExpRate) and the guild exp event (GuildExp, whose client only shows the rate as
    // a multiplier: UIGuildDialog, uiguilddialog.cpp:504) use it. The cut is unchecked: a Debug build checks
    // overflow in this project (CheckForOverflowUnderflow), where the cast threw for a share over uint.MaxValue.
    public static long EventBonus(long gain, int rate) {
        if (gain <= 0 || rate <= 0) {
            return 0;
        }
        return unchecked((uint) ((Int128) gain * rate / FullRate));
    }

    // Whether a running TransferItemBound event lets item move to another character: the event's flag is on, the
    // item has a skin type and no gem in any socket (the client refuses a skin with a gem with its own text, reason 2
    // of Unk_Inventory::FUN_140a66200, inventory.cpp:1673, and the same test in StoreSlot::vfunc_26).
    public static bool TransfersBound(IEnumerable<GameEvent> events, Item item) {
        if (!events.Any(gameEvent => gameEvent.Metadata.Data is TransferItemBound { Enabled: true })) {
            return false;
        }
        if (item.Metadata.Property.SkinType == 0) {
            return false;
        }
        return !(item.Socket?.Sockets.Any(gem => gem != null && gem.ItemId != 0) ?? false);
    }

    // The black market fee rate of the running BlackMarketFeeDiscount events in 1/10000, -1 when none runs (the
    // client's "no event" value, CGameRule::GetBlackMarketFeeDiscountRate). The client keeps the last started event's
    // rate; the server takes the lowest, so overlapping rows never charge more than one of them says. In global mode it
    // takes the last started one, the rate that client shows.
    public static int BlackMarketFeeRate(IEnumerable<GameEvent> events) => BlackMarketFeeRate(events, ClientVersion.IsGms2);

    public static int BlackMarketFeeRate(IEnumerable<GameEvent> events, bool global) {
        if (global) {
            GameEvent? last = LastStarted(events.Where(gameEvent => gameEvent.Metadata.Data is BlackMarketFeeDiscount { Rate: >= 0 and <= FullRate }));
            return last?.Metadata.Data is BlackMarketFeeDiscount lastFee ? lastFee.Rate : -1;
        }
        int rate = -1;
        foreach (GameEvent gameEvent in events) {
            if (gameEvent.Metadata.Data is BlackMarketFeeDiscount fee && fee.Rate is >= 0 and <= FullRate && (rate < 0 || fee.Rate < rate)) {
                rate = fee.Rate;
            }
        }
        return rate;
    }

    // The currency item of a meret market product's money type (CDBPremiumProduct::GetCurrencyItemId): merets 100000,
    // red merets 100001, 0 for anything else, which no sale lowers.
    public static int PremiumCurrencyItemId(MeretMarketCurrencyType currency) => currency switch {
        MeretMarketCurrencyType.Meret => 100000,
        MeretMarketCurrencyType.RedMeret => 100001,
        _ => 0,
    };

    // Whether a sale covers a market category (shopeventmanager.cpp FUN_1407cde30): the currency is the sale's, and
    // its set holds the category's top (the category less its last two digits, when those are not 00), the category,
    // or 0.
    public static bool PremiumSaleCovers(PremiumMarketSale sale, int categoryId, int currency) {
        if (currency != sale.Currency) {
            return false;
        }
        int rest = categoryId % 100;
        if (rest > 0 && sale.CategoryIds.Contains(categoryId - rest)) {
            return true;
        }
        return sale.CategoryIds.Contains(categoryId) || sale.CategoryIds.Contains(0);
    }

    // The price of a meret market product under the running PremiumMarketSale events, the one the market shows, checks
    // and sends in the buy (CDBPremiumProduct::GetSalePrice, commonfiles/meratmarketbasketinfo.cpp:685;
    // CMeratMarketBuy::FUN_140d60a80). The products the server lists carry no coupon flags (PremiumMarketItem
    // writes 0), so only events of the product's currency count, for category 0 and the product's category; the
    // highest rate wins and the price is ceil(price * (10000 - rate) / 10000) (GetDiscountedPrice,
    // shopeventmanager.cpp:97). The client multiplies in 32 bits; the server does not, so a price whose product
    // passes 2^31 is charged the true discount (the client shows a wrapped number there).
    public static long PremiumMarketPrice(long price, MeretMarketCurrencyType currencyType, int categoryId, IEnumerable<GameEvent> events) {
        int currency = PremiumCurrencyItemId(currencyType);
        if (currency == 0 || price <= 0) {
            return price;
        }
        int rate = 0;
        foreach (GameEvent gameEvent in events) {
            if (gameEvent.Metadata.Data is not PremiumMarketSale sale || sale.Rate <= rate) {
                continue;
            }
            if (PremiumSaleCovers(sale, 0, currency) || (categoryId > 0 && PremiumSaleCovers(sale, categoryId, currency))) {
                rate = sale.Rate;
            }
        }
        if (rate <= 0) {
            return price;
        }
        if (rate >= FullRate) {
            return 0;
        }
        return (long) Math.Ceiling((float) (price * (FullRate - rate)) / 10000f);
    }

    // The rate of the running SaleUgcDesign events: the highest, as the client keeps it (gamerule.h:85); the global
    // client keeps the last started event's rate. 0 when none runs.
    public static int UgcDesignRate(IEnumerable<GameEvent> events) => UgcDesignRate(events, ClientVersion.IsGms2);

    public static int UgcDesignRate(IEnumerable<GameEvent> events, bool global) {
        IEnumerable<GameEvent> counting = global && LastStarted(events) is { } last ? [last] : events;
        return counting.Select(gameEvent => gameEvent.Metadata.Data is SaleUgcDesign sale ? sale.Rate : 0).DefaultIfEmpty(0).Max();
    }

    // The price of a design under a SaleUgcDesign rate, as the design window computes it
    // (uiugcitemeditdialog.cpp:1007): no rate, the price; the full rate, 0; else price * (10000 - rate) / 10000 in
    // whole numbers. A rate above the full one is free as well (chosen here; the client does not test it).
    public static long UgcDesignPrice(long price, int rate) {
        if (rate <= 0 || price <= 0) {
            return price;
        }
        if (rate >= FullRate) {
            return 0;
        }
        return price * (FullRate - rate) / FullRate;
    }

    // The event of a plot sale that counts: the global client keeps the last started one's rate.
    public static GameEvent? PlotSale(IEnumerable<GameEvent> events) => PlotSale(events, ClientVersion.IsGms2);

    public static GameEvent? PlotSale(IEnumerable<GameEvent> events, bool global) => global ? LastStarted(events) : events.FirstOrDefault();

    // A plot's contract or extension cost under a UGCMapContractSale or UGCMapExtensionSale rate:
    // ceil(cost * (10000 - rate) / 10000) in whole numbers. In single floats a cost that comes out even was one too high
    // (500000 at 1600 gave 420001). Chosen here: the rate is held to 0..10000.
    public static int PlotSaleCost(int cost, int rate) {
        if (rate <= 0 || cost <= 0) {
            return cost;
        }
        return (int) (((long) cost * (FullRate - Math.Min(rate, FullRate)) + FullRate - 1) / FullRate);
    }

    // The price of a cube under a SaleHousing event, as the build palette computes it (CGameRule, gamerule.cpp:1985):
    // the first row with the item's housing filter and the price's money type gives
    // (int) (price * (1 - rate / 10000) + 0.5) in single floats; no such row, the price. Chosen here: the rate is
    // held to 0..10000, so a data error neither raises the price nor makes it negative (the client does not test it).
    public static int HousingPrice(SaleHousing? sale, int filter, FurnishingCurrencyType currency, int price) {
        if (sale == null) {
            return price;
        }
        foreach (SaleHousingCube cube in sale.Cubes) {
            if (cube.Filter == filter && cube.MoneyType == (short) currency) {
                return (int) ((float) price * (1f - (float) Math.Clamp(cube.Rate, 0, FullRate) / FullRate) + 0.5f);
            }
        }
        return price;
    }

    // The item class a SaleRemake row names (CGameRule, gamerule.cpp): 1 for equip types 13 to 17, 2 for 12 and
    // 18 to 21, 3 for a pet, else 0. A row of class 0 counts for every item.
    public static byte RemakeSaleType(int group, int type, bool isPet) {
        if (group == 1 && type is >= 13 and <= 17) {
            return 1;
        }
        if (group == 1 && type is 12 or >= 18 and <= 21) {
            return 2;
        }
        return (byte) (isPet ? 3 : 0);
    }

    // The rate of the running SaleRemake events for an item class: the higher of the class's rate and the rate of
    // class 0 (CGameRule::GetRemakeSaleRate). Of several events of one class the client keeps the highest rate
    // (Unk_GameRuleRateMap::Recompute, gamerule.h:85), so this does too.
    public static int RemakeSaleRate(IEnumerable<SaleRemake> sales, byte saleType) {
        int rate = 0;
        foreach (SaleRemake sale in sales) {
            if ((sale.ItemType == saleType || sale.ItemType == 0) && sale.Rate > rate) {
                rate = sale.Rate;
            }
        }
        return rate;
    }

    // The rate of the running ExchangeScrollSale events for an exchange scroll table row. The client keeps one rate
    // per row, set as each event starts (CGameEventValueExchangeScrollSale::Set, gameeventvalue.cpp:1580), so of
    // several events of one row the one that started last counts; this takes the latest start, then the higher id
    // (chosen here: the client's order of events that start at the same time is not known).
    public static int ExchangeScrollSaleRate(IEnumerable<GameEvent> events, int exchangeId) {
        GameEvent? last = events
            .Where(gameEvent => gameEvent.Metadata.Data is ExchangeScrollSale sale && sale.ExchangeIds.Contains(exchangeId))
            .OrderBy(gameEvent => gameEvent.Metadata.StartTime).ThenBy(gameEvent => gameEvent.Id)
            .LastOrDefault();
        return (last?.Metadata.Data as ExchangeScrollSale)?.Rate ?? 0;
    }

    // The meso fee of one exchange under an ExchangeScrollSale rate, as the dialog shows it (CExchangeItemInfo::GetMeso
    // and ApplyDiscount, itemexchangescrolltable.cpp:57 and :158): no rate, the fee; else
    // (long) (fee * (1 - rate / 10000) + 0.000001) in doubles. The fee of count exchanges is that times count
    // (GetTotalMeso, :66). Chosen here: the rate is held to 0..10000, so a data error neither raises the fee nor
    // makes it negative (the client takes the rate unsigned and does not test it).
    public static long ExchangeScrollFee(long meso, int rate) {
        if (rate == 0) {
            return meso;
        }
        double kept = 1.0 - (double) Math.Clamp(rate, 0, FullRate) / FullRate;
        return (long) ((double) meso * kept + 1e-06);
    }

    // The discount of a change of attributes: the higher of the sale rate and the character's fee attribute
    // (ReduceRemakeOptionFee 169 for an item, uiitemremakeoptiondialog CanPayRemakePrice; ReducePetRemakeOptionFee
    // 173 for a pet, tabcontentspetremakeoption.cpp:625), which the client turns into a rate out of 10000 as
    // (unsigned) (total / 1000 * 10000) in single floats (itemremakescrolldata.cpp:361 and :379).
    public static int RemakeDiscount(int saleRate, long feeTotal) {
        int feeRate = feeTotal <= 0 ? 0 : (int) Math.Min((float) feeTotal / 1000f * 10000f, int.MaxValue / 2);
        return Math.Max(saleRate, feeRate);
    }

    // The discount of an enchant's materials: the SaleEnchant rate plus the character's ReduceEnchantMaterialFee (65)
    // total turned into a rate out of 10000 (total / 1000 * 10000). The enchant window adds the two the same way for
    // its sale text (uiitemenchantdialog.cpp:992 and :1000, CEquipment::GetAbilityRate, equipment.cpp:731), but it
    // tests the inventory against the counts of the staged item's reply as they are (:1885), so the server lowers
    // them (EnchantIngredientCount). The counts are the server's own, so the rate is taken in whole numbers
    // (feeTotal * 10): the single-float form gives 559 for a total of 56.
    public static int EnchantDiscount(int saleRate, long feeTotal) {
        int feeRate = feeTotal <= 0 ? 0 : (int) Math.Min(Math.Min(feeTotal, int.MaxValue) * 10, int.MaxValue / 2);
        return (int) Math.Min((long) Math.Max(saleRate, 0) + feeRate, int.MaxValue / 2);
    }

    // The count of one ingredient of a change of attributes under a discount, as the dialog shows it
    // (GetDiscountedIngredientCount, itemremakescrolldata.cpp:397): no discount, the count; else the discount is
    // held to 10000 x IngredientFeeReduceLimit and the count is (count * (1 - discount / 10000) + 0.000001) in
    // doubles, cut to a whole number and at least 1. Chosen here: a count of 0 or less stays as it is.
    public static int RemakeIngredientCount(int count, int discount, float reduceLimit) {
        if (discount <= 0 || count <= 0) {
            return count;
        }
        int limit = (int) (FullRate * (double) reduceLimit + 1e-06);
        discount = Math.Min(discount, Math.Max(limit, 0));
        int result = (int) (count * (1.0 - discount / 10000.0) + 1e-06);
        return result < 1 ? 1 : result;
    }

    // The crystal fragments of a pet's change of attributes under a running SalePetCrystal event, before the discount above
    // (CGameRule::ApplyPetCrystalSale @0x14047f720 in CalcPetRemakeCost; the global client's 0x1403047f0 in
    // CLua::CalcPetRemakeIngredient). The limit of that discount is not used here: a rate of 10000 leaves none.
    public static int PetCrystalCount(int count, int rate) {
        if (rate <= 0 || count <= 0) {
            return count;
        }
        return (int) (count * (1.0 - Math.Min(rate, FullRate) / 10000.0) + 1e-06);
    }

    // What the running SAHotTime events add to each special attribute's total: the sum over the events
    // (CGameRule, gamerule.cpp:2896).
    public static Dictionary<SpecialAttribute, long> HotTimeBonus(IEnumerable<SAHotTime> events) {
        var sum = new Dictionary<SpecialAttribute, long>();
        foreach (SAHotTime hotTime in events) {
            foreach (SAHotTimeBonus bonus in hotTime.Bonus) {
                sum[bonus.Attribute] = sum.GetValueOrDefault(bonus.Attribute) + bonus.Value;
            }
        }
        return sum;
    }

    // The bonus of the running DungeonBonusReward events for a clear of the room: the events that name the room
    // or its group, merged as the client merges them (DungeonBonusRewardCtx::Merge, gameeventcontext.cpp:786: the
    // rolls and the two rates summed, the boxes one after the other). Null when no event is for the room. Chosen
    // here: an event that names both the room and its group counts once.
    public static DungeonBonusReward? DungeonBonus(IEnumerable<DungeonBonusReward> events, int dungeonId, DungeonGroupType groupType) {
        DungeonBonusReward? merged = null;
        foreach (DungeonBonusReward bonus in events) {
            bool room = bonus.DungeonId != 0 && bonus.DungeonId == dungeonId;
            bool group = bonus.GroupType != DungeonGroupType.none && bonus.GroupType == groupType;
            if (!room && !group) {
                continue;
            }
            merged = merged == null
                ? bonus with { DungeonId = dungeonId, GroupType = groupType }
                : merged with {
                    MesoRate = merged.MesoRate + bonus.MesoRate,
                    ExpRate = merged.ExpRate + bonus.ExpRate,
                    ItemRolls = (int) Math.Min((long) merged.ItemRolls + bonus.ItemRolls, MaxDungeonBonusRolls),
                    DropBoxIds = merged.DropBoxIds.Concat(bonus.DropBoxIds).ToArray(),
                };
        }
        return merged == null ? null : merged with { ItemRolls = Math.Clamp(merged.ItemRolls, 0, MaxDungeonBonusRolls) };
    }

    // Chosen here: the most times a clear's boxes are rolled again, so a wrong row cannot roll without end.
    public const int MaxDungeonBonusRolls = 10;

    // What a rate of the bonus adds to an amount (DungeonBonusRewardCtx::ApplyMesoRate and ApplyExpRate,
    // gameeventcontext.cpp:799): (amount * rate + 0.001) in doubles, cut to a whole number. A rate of 1 doubles.
    // Chosen here: nothing for a rate or an amount of 0 or less, and no more than int.MaxValue.
    public static int DungeonBonusAmount(long amount, float rate) {
        if (amount <= 0 || !(rate > 0f)) {
            return 0;
        }
        return (int) Math.Min((double) amount * rate + 0.001, int.MaxValue);
    }

    // The first condition item of a CollectItemGroup the player lacks, null when none: an item counts when the
    // bag holds its count of the id and rank, or, for a count of 1, when the id is worn
    // (UICollectItemGroupEventDialog::HasItem, uicollectitemgroupeventdialog.cpp:292). The client shows the event
    // with 2 to 5 conditions only, and such an event alone can be claimed.
    public static RewardItem? CollectMissing(CollectItemGroup collect, Func<int, int, int> bagCount, Func<int, bool> worn) {
        if (collect.Conditions.Length is < MinCollectConditions or > MaxCollectConditions) {
            return collect.Conditions.FirstOrDefault();
        }
        foreach (RewardItem condition in collect.Conditions) {
            if (bagCount(condition.ItemId, condition.Rarity) >= condition.Amount) {
                continue;
            }
            if (condition.Amount == 1 && worn(condition.ItemId)) {
                continue;
            }
            return condition;
        }
        return null;
    }

    public const int MinCollectConditions = 2;
    public const int MaxCollectConditions = 5;

    // The rate a shop's beauty fees are lowered by. The client keeps one rate per shop in each of two slots, picked
    // by the row's value3 (gameevent.cpp:799), and a later event of the list overwrites the slot's rate
    // (CGameRule::SetBeautyShopSaleEvent, gamerule.cpp:638); the flagged slot counts only for a PC room player
    // (PC::FUN_141658f30, pc.cpp:1823), and the server has none, so a flagged row lowers nothing. Of the running
    // unflagged events of the shop this is the rate of the last one by start, then by id: the order the event list
    // is sent in at login.
    public static int BeautyShopRate(IEnumerable<GameEvent> events, int shopId) {
        GameEvent? last = null;
        int rate = 0;
        foreach (GameEvent gameEvent in events) {
            if (gameEvent.Metadata.Data is not SaleBeautyShop sale || sale.Flag || sale.ShopId != shopId) {
                continue;
            }
            if (last == null || gameEvent.StartTime > last.StartTime
                || gameEvent.StartTime == last.StartTime && gameEvent.Id > last.Id) {
                last = gameEvent;
                rate = sale.Rate;
            }
        }
        return rate;
    }

    // The rate of a shop's NpcShopResetPriceSale events. The client keeps one rate per shop and a later event of the
    // list overwrites it (CGameEventValueNpcShopResetPriceSale::Set, gameeventvalue.cpp:1270), so this is the rate
    // of the shop's last running event by start, then by id: the order the event list is sent in at login.
    public static int NpcShopResetRate(IEnumerable<GameEvent> events, int shopId) {
        GameEvent? last = null;
        int rate = 0;
        foreach (GameEvent gameEvent in events) {
            if (gameEvent.Metadata.Data is not NpcShopResetPriceSale sale || sale.ShopId != shopId) {
                continue;
            }
            if (last == null || gameEvent.StartTime > last.StartTime
                || gameEvent.StartTime == last.StartTime && gameEvent.Id > last.Id) {
                last = gameEvent;
                rate = sale.Rate;
            }
        }
        return rate;
    }

    // An instant restock's price under a rate, as the shop window shows it and sends it back (UIShopDialog::UpdateMoney
    // and ResetList, uishopdialog.cpp:3309 and 2552; ApplyDiscount, itemexchangescrolltable.cpp:158):
    // (price * (1 - rate / 10000) + 0.000001) in doubles, cut to a whole number. Chosen here: the rate is held to
    // 0..10000 and a price of 0 or less stays as it is.
    public static int NpcShopResetPrice(int price, int rate) {
        if (price <= 0 || rate <= 0) {
            return price;
        }
        return (int) (price * (1.0 - Math.Min(rate, FullRate) / 10000.0) + 1e-06);
    }

    // The world and channel chat rates of the running SaleChat events. The client keeps each event's rates under its id
    // and reads the highest (CGameRule::SetChatMeratRates and GetWorldChatMeratCost / GetChannelChatMeratCost,
    // gamerule.cpp:728-771; Unk_GameRuleRateMap::Recompute, gamerule.h:85), 0 when none runs. Chosen here: a rate
    // under 0 counts as 0. The global client keeps one pair, the last started event's.
    public static (int World, int Channel) SaleChatRates(IEnumerable<GameEvent> events) => SaleChatRates(events, ClientVersion.IsGms2);

    public static (int World, int Channel) SaleChatRates(IEnumerable<GameEvent> events, bool global) {
        if (global) {
            return LastStarted(events)?.Metadata.Data is SaleChat last ? (Math.Max(last.WorldChatDiscount, 0), Math.Max(last.ChannelChatDiscount, 0)) : (0, 0);
        }
        int world = 0;
        int channel = 0;
        foreach (GameEvent gameEvent in events) {
            if (gameEvent.Metadata.Data is not SaleChat sale) {
                continue;
            }
            world = Math.Max(world, sale.WorldChatDiscount);
            channel = Math.Max(channel, sale.ChannelChatDiscount);
        }
        return (world, channel);
    }

    // The merets a world or channel line costs under a SaleChat rate: the price the client's confirm box shows
    // (FUN_140482050, gamerule.cpp:360), the same rule as NpcShopResetPrice. 5 merets at 2500 cost 3, not 4.
    public static int ChatMeretPrice(int price, int rate) => NpcShopResetPrice(price, rate);

    // A beauty fee under a rate (CGameRule::GetDiscountedPrice): price - price * rate / 10000 in unsigned 32 bit
    // whole numbers. Chosen here: the rate is held to 0..10000 (the client does not test it).
    public static int BeautyShopPrice(int price, int rate) {
        if (price <= 0 || rate <= 0) {
            return price;
        }
        uint discount = unchecked((uint) price * (uint) Math.Min(rate, FullRate)) / FullRate;
        return (int) Math.Max(0, price - discount);
    }

    // The times the helper reward's boxes are given under FindDungeonHelperBonus events: once, and once more per
    // bonus of the running events (the client adds the events' values up). Chosen here: the client only shows the
    // event mark on the helper line while the sum is above 0; the KR rows have value 1 and their notes say one more
    // coin, or twice the coins.
    public static int HelperRewardTimes(IEnumerable<int> bonuses) {
        long sum = 0;
        foreach (int bonus in bonuses) {
            if (bonus > 0) {
                sum += bonus;
            }
        }
        return (int) Math.Min(1 + sum, MaxHelperRewardTimes);
    }

    // Chosen here: a data error cannot multiply the reward without bound.
    public const int MaxHelperRewardTimes = 10;
}
