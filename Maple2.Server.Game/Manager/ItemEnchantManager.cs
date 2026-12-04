using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Serilog;

namespace Maple2.Server.Game.Manager;

public class ItemEnchantManager {
    private const int MaxRate = 100;
    private const int MaxFodderRate = 30;
    private const int MaxExp = 10000;
    private const int ChargeRate = 1;

    private static readonly int[] RequireFodder = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 2, 3, 3, 4];
    private static readonly int[] GainExp = [10000, 10000, 10000, 5000, 5000, 5000, 2500, 2500, 2500, 2000, 3334, 2000, 2000, 1250, 1250];
    private static readonly int[] SuccessRate = [100, 100, 100, 95, 90, 80, 70, 60, 50, 40, 30, 20, 15, 10, 5];
    private static readonly int[] FodderRate = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 10, 7, 5, 4, 2];
    private static readonly int[] FailCharge = [1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 2, 3, 4, 4, 5];

    private static readonly IngredientInfo[][] PeachyCost = new IngredientInfo[15][];

    // TODO: Dynamic catalysts
    static ItemEnchantManager() {
        PeachyCost[0] = Build(802, 4, 20); // 1x
        PeachyCost[1] = Build(802, 4, 20); // 1x
        PeachyCost[2] = Build(802, 4, 20); // 1x
        PeachyCost[3] = Build(579, 2, 15); // 2x
        PeachyCost[4] = Build(611, 2, 16); // 2x
        PeachyCost[5] = Build(872, 4, 21); // 2x
        PeachyCost[6] = Build(604, 2, 15); // 4x
        PeachyCost[7] = Build(826, 3, 21); // 4x
        PeachyCost[8] = Build(1133, 3, 29); // 4x
        PeachyCost[9] = Build(2238, 6, 31); // 5x
        PeachyCost[10] = Build(4828, 13, 78); // 3x
        PeachyCost[11] = Build(6148, 16, 66); // 5x
        PeachyCost[12] = Build(7347, 19, 79); // 5x
        PeachyCost[13] = Build(6374, 17, 69); // 8x
        PeachyCost[14] = Build(7784, 20, 84); // 8x

        IngredientInfo[] Build(int onyx, int chaosOnyx, int crystalFragment) {
            return [
                new IngredientInfo(ItemTag.Onix, onyx),
                new IngredientInfo(ItemTag.ChaosOnix, chaosOnyx),
                new IngredientInfo(ItemTag.CrystalPiece, crystalFragment),
            ];
        }
    }

    private readonly GameSession session;
    private readonly ILogger logger = Log.Logger.ForContext<ItemEnchantManager>();

    public EnchantType Type { get; private set; }

    private Item? upgradeItem;
    private readonly List<IngredientInfo> catalysts;
    private readonly Dictionary<long, Item> fodders;
    private readonly Dictionary<BasicAttribute, BasicOption> attributeDeltas;
    private readonly EnchantRates rates;
    private int fodderWeight;
    // The grade the staged cost and rate were made for (Prepare).
    private int stagedEnchants;
    private int useCharges;
    private EnchantResult enchantResult;
    // The last try (result, level after it, grade) for the dialog's result event (talk event 3), which comes after the
    // stage is spent: at the last grade nothing stays staged.
    // The last Ophelia try (its result, the level after the roll, the grade) for the result line of talk event 3;
    // the roll's Reset clears the staged item before that event comes. A new stage drops it.
    private (EnchantResult Result, int Level, short Rarity)? lastTry;
    // The item of the last stage: the dialog's retry button asks for it again by a talk event alone.
    private EnchantType retryType;
    private long retryUid;

    // Limit break values only
    private long mesoCost;
    private Item? limitBreakItemUpgrade;
    private bool upgraded;

    public ItemEnchantManager(GameSession session) {
        this.session = session;

        catalysts = [];
        fodders = new Dictionary<long, Item>();
        attributeDeltas = new Dictionary<BasicAttribute, BasicOption>();
        rates = new EnchantRates();
    }

    public void Reset() {
        Type = EnchantType.None;
        upgradeItem = null;
        catalysts.Clear();
        fodders.Clear();
        attributeDeltas.Clear();
        rates.Clear();
        fodderWeight = 0;
        useCharges = 0;
        enchantResult = EnchantResult.None;
        mesoCost = 0;
        limitBreakItemUpgrade = null;
        upgraded = false;
    }

    public bool StageItem(EnchantType enchantType, long itemUid) {
        if (enchantType is not (EnchantType.Ophelia or EnchantType.Peachy)) {
            return false;
        }

        Item? item = session.Item.GetGear(itemUid);
        // The client's own test (itemenchantlimittable.cpp:185): an item limit broken, with a time limit, without a
        // row for its subtype in enchantlimittable.xml, outside the row's level band or at its last grade is not
        // staged. Without it the grade passed the last row of every table.
        if (item == null || !CanEnchant(item, item.Enchant?.Enchants ?? 0)) {
            session.Send(ItemEnchantPacket.Error(ItemEnchantError.s_itemenchant_invalid_item));
            NpcTalkEvent(ScriptEventType.EnchantFail, ItemEnchantError.s_itemenchant_invalid_item);
            return false;
        }

        Reset();
        lastTry = null;
        Type = enchantType;
        upgradeItem = item;
        retryType = enchantType;
        retryUid = itemUid;
        int minFodder = Prepare();
        // KMS2 order: the staged item, then the smith's line.
        session.Send(ItemEnchantPacket.StageItem(Type, upgradeItem, catalysts, attributeDeltas, rates, minFodder));
        NpcTalkEvent(ScriptEventType.EnchantSelect);
        return true;
    }

    // The staged item's cost, rate and options for its next grade, with no fodder and no charges chosen.
    // Returns the fodder the grade needs.
    private int Prepare() {
        catalysts.Clear();
        fodders.Clear();
        attributeDeltas.Clear();
        rates.Clear();
        fodderWeight = 0;
        useCharges = 0;
        if (upgradeItem == null) {
            return 0;
        }

        // Ensure this item has an Enchant field set.
        upgradeItem.Enchant ??= new ItemEnchant();
        int enchants = Math.Clamp(upgradeItem.Enchant.Enchants, 0, 14);
        stagedEnchants = upgradeItem.Enchant.Enchants;

        // SaleEnchant and ReduceEnchantMaterialFee lower each count, held to IngredientFeeReduceLimit; the reply
        // and the charge use the same counts (EventSaleRules.EnchantDiscount). The 10% exp payback of a failed Peachy
        // try stays on the full cost (PayBackExp): KR's limit of 0.5 keeps it under what was paid.
        int discount = EventSaleRules.EnchantDiscount(EventSaleRules.HighestRate(session.FindEvent(GameEventType.SaleEnchant)),
            session.Player.Stats.Values[SpecialAttribute.ReduceEnchantMaterialFee].Total);
        float reduceLimit = Constants.IngredientFeeReduceLimit;
        foreach (IngredientInfo ingredient in GetRequiredCatalysts()) {
            catalysts.Add(discount <= 0 ? ingredient
                : new IngredientInfo(ingredient.Tag, EventSaleRules.RemakeIngredientCount(ingredient.Amount, discount, reduceLimit)));
        }
        foreach ((BasicAttribute attribute, BasicOption option) in GetEnchant(session, upgradeItem).BasicOptions) {
            attributeDeltas[attribute] = option;
        }

        switch (Type) {
            case EnchantType.Ophelia:
                rates.Success = SuccessRate[enchants];
                break;
            case EnchantType.Peachy:
                rates.Success = MaxRate;
                break;
        }
        return RequiredFodder(enchants);
    }

    private ConstantsTable Constants => session.ServerTableMetadata.ConstantsTable;

    // The limit row is the client's equip subtype (GearScoreRules.SubType: in KR data the id's digits equal it), not the server pack's:
    // KR Live has 0 for most weapons (the Cruelty Throwing Star 13400021: 0 there, 34 in the client), which no row
    // has, so every such item was refused while the client listed it.
    private bool CanEnchant(Item item, int enchants) => ItemEnchantRules.CanEnchant(session.ServerTableMetadata.EnchantLimitTable,
        item.Metadata.Property.Type, GearScoreRules.SubType(item.Id), item.Metadata.Limit.Level, item.Metadata.Limit.EnableEnchant,
        enchants, item.LimitBreak?.Level ?? 0, item.ExpiryTime);

    // The staged Ophelia try's rate, the client dialog's total (m_23c): a running EnchantRate event for the level the
    // try reaches raises the base rate the way the dialog shows it, and the fodder and charge rates add on top. The
    // packets keep the base rate; the client raises it itself.
    internal float OpheliaRate() {
        int raise = upgradeItem == null ? 0
            : EventSaleRules.EnchantRateRaise(session.FindEvent(GameEventType.EnchantRate), (upgradeItem.Enchant?.Enchants ?? 0) + 1);
        return EventSaleRules.EnchantSuccessWithEvent(rates.Success, raise) + rates.Fodder + rates.Charge;
    }

    // The copies the next grade asks for: none below the KR open level and rarity (FodderOpen).
    private int RequiredFodder(int enchants) {
        return FodderOpen(enchants) ? RequireFodder[enchants] : 0;
    }

    private bool FodderOpen(int enchants) {
        return upgradeItem != null && ItemEnchantRules.FodderOpen(enchants + 1, upgradeItem.Rarity,
            Constants.EnchantEquipIngredientOpenLevel, Constants.EnchantEquipIngredientOpenRank);
    }

    public bool UpdateFodder(long itemUid, bool add) {
        if (upgradeItem == null) {
            return false;
        }

        int enchants = Math.Clamp(upgradeItem.Enchant?.Enchants ?? 0, 0, 14);
        if (FodderRate[enchants] <= 0 || !FodderOpen(enchants)) {
            return false; // If adding fodder does not improve rate, restrict it.
        }

        if (add) {
            // Prevent adding more fodder if it won't help.
            if (Type is EnchantType.Ophelia && rates.Total >= MaxRate) {
                NpcTalkEvent(ScriptEventType.EnchantFail, ItemEnchantError.max_fodder);
                return false;
            }

            // Can't go over 30% rate with fodders. KR answers a copy past the needed ones at the cap with the
            // excess_fodder line (event 5), not max_fodder.
            if (Type is EnchantType.Ophelia && fodders.Count >= RequiredFodder(enchants) && rates.Success + rates.Fodder >= MaxFodderRate) {
                NpcTalkEvent(ScriptEventType.EnchantFail, ItemEnchantError.excess_fodder);
                return false;
            }

            // Cannot add the same fodder twice.
            if (fodders.ContainsKey(itemUid)) {
                return false;
            }

            Item? item = session.Item.Inventory.Get(itemUid);
            if (item == null) {
                session.Send(ItemEnchantPacket.Error(ItemEnchantError.s_itemenchant_lack_ingredient));
                NpcTalkEvent(ScriptEventType.EnchantFail, ItemEnchantError.s_itemenchant_lack_ingredient);
                return false;
            }
            if (!IsUsableFodder(upgradeItem, item)) {
                logger.Debug("Can't add fodder, invalid item: {Id}", item.Id);
                return false;
            }

            fodders.Add(itemUid, item);
            fodderWeight += GetFodderWeight(upgradeItem, item);
        } else {
            if (!fodders.Remove(itemUid, out Item? removed)) {
                return false;
            }

            fodderWeight -= GetFodderWeight(upgradeItem, removed);
        }

        switch (Type) {
            case EnchantType.Ophelia:
                int extra = fodderWeight - RequiredFodder(enchants);
                int maxFodder = Math.Max(0, MaxFodderRate - rates.Success);
                rates.Fodder = Math.Clamp(extra * FodderRate[enchants], 0, maxFodder);

                // Recompute charges in case we are over max.
                SetCharges(useCharges);
                session.Send(ItemEnchantPacket.UpdateCharges(fodders.Keys, useCharges, fodderWeight, rates));
                break;
            case EnchantType.Peachy:
                session.Send(ItemEnchantPacket.UpdateFodder(fodders.Keys, fodderWeight));
                break;
        }
        return true;
    }

    // GM debug buttons: the item's stored fail charges are filled or emptied.
    public bool DebugFailCharges(long itemUid, bool fill) {
        // The enchant window also lists worn gear, so look in the bag and in the equips.
        Item? item = session.Item.GetGear(itemUid);
        if (item == null) {
            return false;
        }

        item.Enchant ??= new ItemEnchant();
        item.Enchant.Charges = Util.DebugButtonRules.FailCharges(fill, MaxRate, ChargeRate);
        session.Send(ItemInventoryPacket.UpdateItem(item));
        if (upgradeItem?.Uid == itemUid && useCharges > item.Enchant.Charges) {
            SetCharges(item.Enchant.Charges);
            session.Send(ItemEnchantPacket.UpdateCharges(fodders.Keys, useCharges, fodderWeight, rates));
        }
        return true;
    }

    public bool UpdateCharges(int count) {
        if (upgradeItem == null || count < 0 || count > upgradeItem.Enchant?.Charges) {
            return false;
        }

        SetCharges(count);
        session.Send(ItemEnchantPacket.UpdateCharges(fodders.Keys, useCharges, fodderWeight, rates));
        return true;
    }

    // GM debug button (RequestItemEnchant 15, no body): the staged enchant succeeds at once, nothing is consumed.
    public bool DebugForceEnchant() {
        if (upgradeItem == null || !Util.DebugButtonRules.ForceEnchantAllowed(upgradeItem.Enchant?.Enchants ?? 0)) {
            return false;
        }

        return Enchant(upgradeItem.Uid, force: true);
    }

    // GM debug buttons (RequestItemEnchant 16): the ingredients of the staged enchant are put in the bag.
    public bool DebugFillIngredients(long itemUid, int requested) {
        if (upgradeItem == null || upgradeItem.Uid != itemUid) {
            return false;
        }

        foreach (IngredientInfo ingredient in catalysts) {
            int held = session.Item.Inventory.Filter(item => item.Metadata.Property.Tag == ingredient.Tag).Sum(item => item.Amount);
            // The enchant cost names a tag, not an item: take the first material item that carries the tag.
            ItemMetadata? material = null;
            for (int id = Util.DebugButtonRules.MaterialIdFirst; id <= Util.DebugButtonRules.MaterialIdLast && material == null; id++) {
                if (session.ItemMetadata.TryGet(id, out ItemMetadata? metadata) && metadata.Property.Tag == ingredient.Tag) {
                    material = metadata;
                }
            }
            if (material == null) {
                logger.Debug("Enchant debug fill: no material item with tag {Tag}", ingredient.Tag);
                continue;
            }

            // The amount comes from the packet: no more than a few full stacks of the material.
            int amount = Util.DebugButtonRules.FillAmount(requested, ingredient.Amount, held, material.Property.SlotMax);
            if (amount <= 0) {
                continue;
            }

            Item? give = session.Field?.ItemDrop.CreateItem(material.Id, amount: amount);
            if (give == null) {
                continue;
            }

            session.Item.Inventory.Add(give, true);
        }
        return true;
    }

    public bool Enchant(long itemUid, bool force = false) {
        Item? item = session.Item.GetGear(itemUid);
        // A request for an item that is gone or is not the staged one: error 1, the client's invalid-item
        // notice (OnItemEnchant mode 12, scenestategame.cpp:6190), not silence.
        if (item == null || upgradeItem == null || upgradeItem.Uid != item.Uid) {
            session.Send(ItemEnchantPacket.Error(ItemEnchantError.s_itemenchant_invalid_item));
            NpcTalkEvent(ScriptEventType.EnchantFail, ItemEnchantError.s_itemenchant_invalid_item);
            return false;
        }

        upgradeItem.Enchant ??= new ItemEnchant();
        // The staged item may have reached the last grade by the enchant before this one.
        if (!CanEnchant(upgradeItem, upgradeItem.Enchant.Enchants)) {
            session.Send(ItemEnchantPacket.Error(ItemEnchantError.s_itemenchant_invalid_item));
            NpcTalkEvent(ScriptEventType.EnchantFail, ItemEnchantError.s_itemenchant_invalid_item);
            return false;
        }
        // The grade changed since the stage (an enchant scroll on the staged item, EnchantScrollHandler): the staged
        // cost and rate are those of the old grade. The item is staged again at its grade, as a new stage would show
        // it, and this try is not made.
        if (upgradeItem.Enchant.Enchants != stagedEnchants) {
            int minFodder = Prepare();
            session.Send(ItemEnchantPacket.StageItem(Type, upgradeItem, catalysts, attributeDeltas, rates, minFodder));
            return false;
        }
        int enchants = Math.Clamp(upgradeItem.Enchant.Enchants, 0, 14);
        if (!force && fodderWeight < RequiredFodder(enchants)) {
            // The client shows a line for error 3 (OnItemEnchant mode 12, scenestategame.cpp:6196); the
            // smith's line alone needs an open talk script.
            session.Send(ItemEnchantPacket.Error(ItemEnchantError.s_itemenchant_lack_ingredient));
            NpcTalkEvent(ScriptEventType.EnchantFail, ItemEnchantError.not_enough_fodder);
            return false;
        }

        // ConsumeMaterial sends error 3 itself at each refusal; the client gets it once.
        if (!force && !ConsumeMaterial()) {
            NpcTalkEvent(ScriptEventType.EnchantFail, ItemEnchantError.s_itemenchant_lack_ingredient);
            return false;
        }

        void ApplyEnchantStats() {
            // GetBasicOptions() again to ensure rates match those in table.
            // This *MUST* be called before incrementing Enchants.
            foreach ((BasicAttribute attribute, BasicOption option) in GetEnchant(session, upgradeItem).BasicOptions) {
                if (upgradeItem.Enchant.BasicOptions.TryGetValue(attribute, out BasicOption existing)) {
                    upgradeItem.Enchant.BasicOptions[attribute] = option + existing;
                } else {
                    upgradeItem.Enchant.BasicOptions[attribute] = option;
                }
            }
            upgradeItem.Enchant.Enchants++;
        }

        switch (Type) {
            case EnchantType.Ophelia:
                // The client asks first (s_itemenchant_exp_payback): an Ophelia try clears the Peachy exp,
                // which the client also drops on a grade change (CItemEnchantInfo::IncreaseLevel), and gives
                // back a tenth of the materials spent on it. The result packet carries the item with no exp.
                // The exp stays when the refund could not be made, so nothing is lost.
                if (upgradeItem.Enchant.EnchantExp > 0) {
                    int exp = upgradeItem.Enchant.EnchantExp;
                    if (force || PayBackExp(enchants, exp)) {
                        upgradeItem.Enchant.EnchantExp = 0;
                    } else {
                        logger.Warning("Enchant exp refund not made, exp kept: item {Uid}, exp {Exp}", upgradeItem.Uid, exp);
                    }
                }

                float roll = Random.Shared.NextSingle() * MaxRate;
                float totalRate = OpheliaRate();
                enchantResult = force || roll < totalRate ? EnchantResult.Success : EnchantResult.Fail;
                logger.Debug("Enchant result: {Roll} / {Total} = {Result}", roll, totalRate, enchantResult.ToString());

                if (enchantResult == EnchantResult.Success) {
                    ApplyEnchantStats();

                    // KMS2 order: the result, then the quest and trophy updates.
                    session.Send(ItemEnchantPacket.Success(upgradeItem, attributeDeltas));
                    session.ConditionUpdate(ConditionType.enchant_result, codeLong: (int) EnchantResult.Success, targetLong: upgradeItem.Enchant.Enchants);
                    ChatUtil.SendEnchantAnnouncement(session, upgradeItem);
                    RefreshWorn(upgradeItem);
                } else {
                    int gain = ItemEnchantRules.FailChargeGain(upgradeItem.Enchant.Charges, FailCharge[enchants],
                        Constants.EnchantFailStackTakeMaxCount);
                    upgradeItem.Enchant.Charges += gain;
                    // The client shows the last int as the charges gained (s_itemenchant_fail_stack, +{0}).
                    session.Send(ItemEnchantPacket.Failure(upgradeItem, gain));
                    session.ConditionUpdate(ConditionType.enchant_result, codeLong: (int) EnchantResult.Fail, targetLong: upgradeItem.Enchant.Enchants);
                }

                lastTry = (enchantResult, upgradeItem.Enchant.Enchants, (short) upgradeItem.Rarity);

                // What was staged is spent: a request that follows without a new stage pays the cost of the
                // item's grade as it is now, at that grade's rate, with no fodder and no charges. The last grade
                // has no next cost (the tables end with it): nothing stays staged.
                if (CanEnchant(upgradeItem, upgradeItem.Enchant.Enchants)) {
                    Prepare();
                } else {
                    Reset();
                }
                return true;
            case EnchantType.Peachy:
                upgradeItem.Enchant.EnchantExp += force ? MaxExp : GainExp[enchants];
                if (upgradeItem.Enchant.EnchantExp >= MaxExp) {
                    upgradeItem.Enchant.EnchantExp = 0;
                    ApplyEnchantStats();

                    session.Send(ItemEnchantPacket.Success(upgradeItem, attributeDeltas));
                    session.Send(ItemEnchantPacket.UpdateExp(itemUid, 0));
                    session.ConditionUpdate(ConditionType.enchant_result, codeLong: (int) EnchantResult.Success, targetLong: upgradeItem.Enchant.Enchants);
                    ChatUtil.SendEnchantAnnouncement(session, upgradeItem);
                    RefreshWorn(upgradeItem);
                    Reset();
                } else {
                    // Just clear the fodder as the same details are reused.
                    fodders.Clear();
                    fodderWeight = 0;

                    session.Send(ItemEnchantPacket.UpdateExp(itemUid, upgradeItem.Enchant.EnchantExp));
                }

                return true;
            default:
                return false;
        }
    }

    // The item a material tag pays out as, from the tag rows of the client's table/itemdata.xml
    // (CItemDataTable::LoadTagItemIds), as the dismantle refund.
    private static readonly Dictionary<ItemTag, int> TagItemIds = new() {
        [ItemTag.Onix] = 40100023,
        [ItemTag.ChaosOnix] = 40100024,
        [ItemTag.CrystalPiece] = 40100001,
    };

    // Makes every refund stack first and gives them only when all were made; false (nothing given) otherwise.
    private bool PayBackExp(int enchants, int exp) {
        var refund = new List<Item>();
        foreach (IngredientInfo ingredient in PeachyCost[enchants]) {
            int amount = ItemEnchantRules.ExpPayback(exp, GainExp[enchants], ingredient.Amount);
            if (amount <= 0 || !TagItemIds.TryGetValue(ingredient.Tag, out int id) ||
                !session.ItemMetadata.TryGet(id, out ItemMetadata? metadata)) {
                continue;
            }
            foreach (int stack in DismantleRules.Stacks(amount, metadata.Property.SlotMax)) {
                Item? item = session.Field?.ItemDrop.CreateItem(id, amount: stack);
                if (item == null) {
                    return false;
                }
                refund.Add(item);
            }
        }
        // The rows are made at owner 0 and go to the bag in memory, so the session save writes them with the cleared
        // exp and the spent materials: made as the character's at once (an add of a new item), a crash before that
        // save kept the exp on the item and the refund, so the next try paid it back again.
        using (GameStorage.Request db = session.GameStorage.Context()) {
            for (int i = 0; i < refund.Count; i++) {
                Item? made = db.CreateItem(0, refund[i]);
                if (made == null) {
                    return false;
                }
                refund[i] = made;
            }
        }
        // The exp is cleared here, before a stack can be mailed: that mail stores the item with the bag.
        upgradeItem!.Enchant!.EnchantExp = 0;
        // A full bag mails a stack with the bag and the worn items (the try's price taken, the exp cleared) in one
        // save (MailWithBag); alone, as before, only when that save fails.
        foreach (Item item in refund) {
            if (!session.Item.Inventory.Add(item, true) && !session.Item.MailWithBag(item) && !session.Item.MailHeldItem(item)) {
                logger.Error("Enchant exp refund {ItemId} x{Amount} of {CharacterId} not given", item.Id, item.Amount, session.CharacterId);
            }
        }
        return true;
    }

    // session.Item must be locked before calling.
    // Consumes materials and charges for this upgrade.
    private bool ConsumeMaterial() {
        if (upgradeItem?.Enchant == null) {
            return false;
        }

        lock (session.Item) {
            // Validate charges, fodder, catalyst
            if (upgradeItem.Enchant.Charges < useCharges) {
                session.Send(ItemEnchantPacket.Error(ItemEnchantError.s_itemenchant_lack_ingredient));
                return false;
            }
            // Each copy is looked at again: it can be gone, locked or changed since it was added.
            foreach ((long fodderUid, _) in fodders) {
                Item? item = session.Item.Inventory.Get(fodderUid);
                if (item == null || !IsUsableFodder(upgradeItem, item)) {
                    session.Send(ItemEnchantPacket.Error(ItemEnchantError.s_itemenchant_lack_ingredient));
                    return false;
                }
            }

            // Missing Crystal Fragments are paid in mesos, as the client's ingredient list shows (s_itemenchant_fee).
            long fee = 0;
            List<IngredientInfo> consume = new(catalysts.Count);
            foreach (IngredientInfo catalyst in catalysts) {
                int amount = catalyst.Amount;
                if (catalyst.Tag == ItemTag.CrystalPiece) {
                    int held = (int) Math.Min(session.Item.Inventory.SpendableCount(ItemTag.CrystalPiece), int.MaxValue);
                    fee = ItemEnchantRules.CrystalFragmentShortfallFee(amount, held);
                    if (fee > 0) {
                        amount = held;
                    }
                }
                if (amount > 0) {
                    consume.Add(new IngredientInfo(catalyst.Tag, amount));
                }
            }
            // The fee is taken here in one step, so a spend elsewhere cannot leave it unpaid once the catalysts are
            // gone; its balance is sent where the take used to be.
            if (fee > 0 && (!LimitBreakRules.CanPay(session.Currency.Meso, fee) || !session.Currency.TryTakeMeso(fee, notify: false))) {
                session.Send(ItemEnchantPacket.Error(ItemEnchantError.s_itemenchant_lack_ingredient));
                return false;
            }

            // Note: All validation should be above this point.
            if (!session.Item.Inventory.Consume(consume)) {
                session.Currency.ReturnMeso(fee, notify: false);
                session.Send(ItemEnchantPacket.Error(ItemEnchantError.s_itemenchant_lack_ingredient));
                return false;
            }
            if (fee > 0) {
                session.Currency.NotifyMeso();
            }

            foreach ((long fodderUid, _) in fodders) {
                if (!session.Item.Inventory.Consume(fodderUid, 1)) {
                    logger.Fatal("Failed to consume item {ItemUid}", fodderUid);
                    throw new InvalidOperationException($"Fatal: Consuming item: {fodderUid}");
                }
            }

            upgradeItem.Enchant.Charges -= useCharges;

            return true;
        }
    }

    private IEnumerable<IngredientInfo> GetRequiredCatalysts() {
        if (upgradeItem == null) {
            yield break;
        }

        int enchants = upgradeItem.Enchant?.Enchants ?? 0;
        IEnumerable<IngredientInfo> costs = Type == EnchantType.Peachy ? PeachyCost[enchants] : Core.Formulas.Enchant.GetEnchantCost(upgradeItem);
        foreach (IngredientInfo cost in costs) {
            yield return cost;
        }
    }

    public static ItemEnchant GetEnchant(GameSession session, Item upgradeItem, int target = -1) {
        return GetEnchant(session.ServerTableMetadata.EnchantOptionTable, upgradeItem, target);
    }

    public static ItemEnchant GetEnchant(EnchantOptionTable table, Item upgradeItem, int target = -1) {
        int enchantLevel = Math.Clamp(target >= 0 ? target : (upgradeItem.Enchant?.Enchants ?? 0) + 1, 1, 15);
        var itemEnchant = new ItemEnchant();
        EnchantOptionMetadata? entry = table.Entries.Values.FirstOrDefault(
            e => e.Slot == upgradeItem.Type.Type &&
                 e.EnchantLevel == enchantLevel &&
                 e.Rarity == upgradeItem.Rarity &&
                 e.MinLevel <= upgradeItem.Metadata.Limit.Level &&
                 e.MaxLevel >= upgradeItem.Metadata.Limit.Level);
        if (entry == null) {
            return itemEnchant;
        }
        foreach (BasicAttribute attribute in entry.Attributes) {
            // The client reads an enchant option as rate * 1000 (BaseOption::GetRate).
            itemEnchant.BasicOptions[attribute] = new BasicOption(entry.Rate);
        }
        itemEnchant.Enchants = enchantLevel;
        return itemEnchant;
    }

    // Prevent user from using more charges than needed
    private void SetCharges(int count) {
        // Charges are only relevant to Ophelia.
        if (Type != EnchantType.Ophelia) {
            useCharges = 0;
            return;
        }

        // The rate before charges is the one the try rolls (OpheliaRate, raised by a running EnchantRate event), so no
        // charge is taken once the try is already at 100.
        float rateWithoutCharges = Math.Clamp(OpheliaRate() - rates.Charge, 0f, MaxRate);
        int maxCharges = (int) Math.Ceiling((MaxRate - rateWithoutCharges) / ChargeRate);
        useCharges = Math.Clamp(count, 0, maxCharges);
        rates.Charge = Math.Clamp(useCharges * ChargeRate, 0, MaxRate);
    }

    private static int GetFodderWeight(Item item, Item fodder) {
        if (!item.Type.IsDagger && !item.Type.IsThrowingStar) {
            return 1;
        }

        // For Dagger/ThrowingStar, Toad's Toolkit is valued as 2 fodder.
        return IsValidToolkit(item, fodder) ? 2 : 1;
    }

    // A copy the client lists (UIItemEnchantDialog::FUN_1419c9260): not the staged item itself, usable (PC::CanUseItem,
    // whose first test CItem::FUN_140528980 refuses an expired item), not locked or unlocking (CItem::FUN_140528e20:
    // lock state 1, or state 0 with the unlock time ahead), and of the item's id and rarity or a toolkit of its rarity.
    // An expired copy is also one the inventory will not consume, so letting it through would take the catalysts and
    // the fee before the copy fails.
    private static bool IsUsableFodder(Item item, Item fodder) {
        if (fodder.Uid == item.Uid || fodder.IsExpired() || fodder.IsLocked || fodder.UnlockTime > DateTimeOffset.UtcNow.ToUnixTimeSeconds()) {
            return false;
        }
        return IsValidFodder(item, fodder);
    }

    private static bool IsValidFodder(Item item, Item fodder) {
        return fodder.Id == item.Id && fodder.Rarity == item.Rarity || IsValidToolkit(item, fodder);
    }

    private static bool IsValidToolkit(Item item, Item fodder) {
        return fodder.Metadata.Property.Tag switch {
            ItemTag.EnchantJockerItemNormal => item.Rarity == 1,
            ItemTag.EnchantJockerItemRare => item.Rarity == 2,
            ItemTag.EnchantJockerItemElite => item.Rarity == 3,
            ItemTag.EnchantJockerItemExcellent => item.Rarity == 4,
            ItemTag.EnchantJockerItemLegendary => item.Rarity == 5,
            ItemTag.EnchantJockerItemEpic => item.Rarity == 6,
            _ => false,
        };
    }

    public void NpcTalkEvent(ScriptEventType scriptEventType, ItemEnchantError error = ItemEnchantError.s_itemenchant_unknown_err) {
        if (scriptEventType == ScriptEventType.EnchantComplete && lastTry is { } done) {
            session.NpcScript?.EnchantResultScript(scriptEventType, done.Result, error, done.Level, done.Rarity);
            lastTry = null;
            Reset();
            return;
        }
        session.NpcScript?.EnchantResultScript(scriptEventType, enchantResult, error, upgradeItem?.Enchant?.Enchants ?? 0, (short) (upgradeItem?.Rarity ?? 0));
        if (scriptEventType == ScriptEventType.EnchantComplete) {
            Reset();
        }
    }

    // The dialog's retry button (UIItemEnchantDialog::OnRetry, uiitemenchantdialog.cpp:781) clears its slots
    // and sends talk event 4. KMS2 stages the same item again: the client resets its cost, rate and the listed
    // copies on the stage packet only (OnEnchantInfoPacket), not on a result.
    public bool Retry() {
        if (retryUid == 0) {
            return false;
        }
        // StageItem answers an item that is gone or can go no further with error 1 itself.
        return StageItem(retryType, retryUid);
    }

    // The window also takes worn gear: a new grade or limit break of a worn item changes the player's stats and gear
    // score, which are rebuilt as at an equip change. A bag item's grade counts once it is worn.
    private void RefreshWorn(Item item) {
        if (session.Item.Equips.Gear.Values.Any(gear => gear.Uid == item.Uid)) {
            session.Stats.Refresh();
        }
    }

    #region Limit Break
    public bool StageLimitBreakItem(long itemUid) {
        // Must happen due to this function triggering automatically upon upgrading. Without it, the animation does not play.
        if (upgraded) {
            upgraded = false;
            return false;
        }
        Item? item = session.Item.GetGear(itemUid);
        // A new item has neither record yet: it counts as level 0 and enchant 0.
        if (item == null || !LimitBreakRules.IsItem(item.Metadata.Property.LimitBreakMaxLevel,
                item.LimitBreak?.Level ?? 0, item.Enchant?.Enchants ?? 0)) {
            session.Send(LimitBreakPacket.Error(LimitBreakError.s_unlimited_enchant_err_invalid_item));
            return false;
        }

        item.LimitBreak ??= new ItemLimitBreak();
        if (LimitBreakRules.IsMaxLevel(item.Metadata.Property.LimitBreakMaxLevel, item.LimitBreak.Level)) {
            session.Send(LimitBreakPacket.Error(LimitBreakError.s_unlimited_enchant_err_max_unlimited_grade));
            return false;
        }

        Reset();
        upgradeItem = item;

        foreach (IngredientInfo ingredient in Core.Formulas.LimitBreak.GetCatalysts(item.LimitBreak.Level)) {
            catalysts.Add(ingredient);
        }

        mesoCost = Core.Formulas.LimitBreak.MesoCost(item.LimitBreak.Level);

        limitBreakItemUpgrade = item.Clone();

        if (!session.ServerTableMetadata.UnlimitedEnchantOptionTable.Entries.TryGetValue(limitBreakItemUpgrade.Type.Type, out Dictionary<int, UnlimitedEnchantOptionTable.Option>? levelDictionary) ||
            !levelDictionary.TryGetValue(limitBreakItemUpgrade.LimitBreak!.Level + 1, out UnlimitedEnchantOptionTable.Option? optionMetadata)) {
            session.Send(LimitBreakPacket.Error(LimitBreakError.s_unlimited_enchant_err_invalid_item));
            return false;
        }

        foreach ((BasicAttribute attribute, int value) in optionMetadata.Values) {
            if (limitBreakItemUpgrade.LimitBreak.BasicOptions.TryGetValue(attribute, out BasicOption existing)) {
                limitBreakItemUpgrade.LimitBreak.BasicOptions[attribute] = existing + new BasicOption(value);
            } else {
                limitBreakItemUpgrade.LimitBreak.BasicOptions[attribute] = new BasicOption(value);
            }
        }
        foreach ((BasicAttribute attribute, float rate) in optionMetadata.Rates) {
            if (limitBreakItemUpgrade.LimitBreak.BasicOptions.TryGetValue(attribute, out BasicOption existing)) {
                limitBreakItemUpgrade.LimitBreak.BasicOptions[attribute] = existing + new BasicOption(rate);
            } else {
                limitBreakItemUpgrade.LimitBreak.BasicOptions[attribute] = new BasicOption(rate);
            }
        }
        foreach ((SpecialAttribute attribute, int value) in optionMetadata.SpecialValues) {
            if (limitBreakItemUpgrade.LimitBreak.SpecialOptions.TryGetValue(attribute, out SpecialOption existing)) {
                limitBreakItemUpgrade.LimitBreak.SpecialOptions[attribute] = existing + new SpecialOption(value);
            } else {
                limitBreakItemUpgrade.LimitBreak.SpecialOptions[attribute] = new SpecialOption(value);
            }
        }
        foreach ((SpecialAttribute attribute, float rate) in optionMetadata.SpecialRates) {
            if (limitBreakItemUpgrade.LimitBreak.SpecialOptions.TryGetValue(attribute, out SpecialOption existing)) {
                limitBreakItemUpgrade.LimitBreak.SpecialOptions[attribute] = existing + new SpecialOption(rate);
            } else {
                limitBreakItemUpgrade.LimitBreak.SpecialOptions[attribute] = new SpecialOption(rate);
            }
        }

        limitBreakItemUpgrade.LimitBreak.Level++;
        if (limitBreakItemUpgrade.Enchant != null) {
            limitBreakItemUpgrade.Enchant.Enchants = 0;
        }
        // The newest KMS2 build has no meso field: the fee is a fifth ingredient, crystal fragments (the fee in
        // thousands), and the client shows 1000 meso for each fragment the player lacks.
        session.Send(LimitBreakPacket.StageItem(item, limitBreakItemUpgrade,
            [.. catalysts, new IngredientInfo(ItemTag.CrystalPiece, LimitBreakRules.Fragments(mesoCost))]));

        return true;
    }

    public bool LimitBreakEnchant(long itemUid) {
        Item? item = session.Item.GetGear(itemUid);
        if (item == null || upgradeItem == null || limitBreakItemUpgrade?.LimitBreak == null ||
            !LimitBreakRules.IsItem(item.Metadata.Property.LimitBreakMaxLevel,
                item.LimitBreak?.Level ?? 0, item.Enchant?.Enchants ?? 0) ||
            !LimitBreakRules.IsStaged(upgradeItem.Uid, limitBreakItemUpgrade.LimitBreak.Level, item.Uid, item.LimitBreak?.Level ?? 0)) {
            session.Send(LimitBreakPacket.Error(LimitBreakError.s_unlimited_enchant_err_invalid_item));
            return false;
        }

        item.LimitBreak ??= new ItemLimitBreak();
        if (LimitBreakRules.IsMaxLevel(item.Metadata.Property.LimitBreakMaxLevel, item.LimitBreak.Level)) {
            session.Send(LimitBreakPacket.Error(LimitBreakError.s_unlimited_enchant_err_max_unlimited_grade));
            return false;
        }

        if (!ConsumeLimitBreakMaterial()) {
            return false;
        }

        upgradeItem.LimitBreak = limitBreakItemUpgrade.LimitBreak.Clone();
        if (upgradeItem.Enchant != null) {
            upgradeItem.Enchant.Enchants = 0;
        }
        session.Send(LimitBreakPacket.LimitBreak(upgradeItem));
        if (upgradeItem.LimitBreak.Level == upgradeItem.Metadata.Property.LimitBreakMaxLevel) {
            session.Send(LimitBreakPacket.Error(LimitBreakError.s_unlimited_enchant_err_max_unlimited_grade));
        }
        RefreshWorn(upgradeItem);
        session.ConditionUpdate(ConditionType.unlimited_enchant);
        upgraded = true;
        return true;
    }

    private bool ConsumeLimitBreakMaterial() {
        if (upgradeItem?.LimitBreak == null) {
            return false;
        }

        lock (session.Item) {
            // The fee is paid in the crystal fragments the player owns, and in meso for the rest (the client's
            // fee text). Nothing is taken unless everything can be; KMS2 takes the meso before the materials.
            long owned = session.Item.Inventory.SpendableCount(ItemTag.CrystalPiece);
            (int fragments, long meso) = LimitBreakRules.Fee(mesoCost, owned);
            // Checked and taken in one step; the balance is sent where the take used to be.
            if (!LimitBreakRules.CanPay(session.Currency.Meso, meso) || !session.Currency.TryTakeMeso(meso, notify: false)) {
                session.Send(LimitBreakPacket.Error(LimitBreakError.s_unlimited_enchant_err_lack_meso));
                return false;
            }
            foreach (IngredientInfo catalyst in catalysts) {
                if (session.Item.Inventory.SpendableCount(catalyst.Tag) < catalyst.Amount) {
                    session.Currency.ReturnMeso(meso, notify: false);
                    session.Send(LimitBreakPacket.Error(LimitBreakError.s_unlimited_enchant_err_lack_ingredient));
                    return false;
                }
            }

            if (meso > 0) {
                session.Currency.NotifyMeso();
            }
            List<IngredientInfo> materials = [.. catalysts];
            if (fragments > 0) {
                materials.Add(new IngredientInfo(ItemTag.CrystalPiece, fragments));
            }
            if (!session.Item.Inventory.Consume(materials)) {
                throw new InvalidOperationException("Failed to consume limit break materials after validating");
            }
            return true;
        }
    }
    #endregion
}
