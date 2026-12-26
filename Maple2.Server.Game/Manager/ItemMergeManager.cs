using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Formulas;
using Maple2.Server.Game.LuaFunctions;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools;
using Serilog;

namespace Maple2.Server.Game.Manager;

public sealed class ItemMergeManager {

    private readonly GameSession session;

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    private ConstantsTable Constants => session.ServerTableMetadata.ConstantsTable;
    // ReSharper restore All
    #endregion

    private readonly ILogger logger = Log.Logger.ForContext<ItemMergeManager>();

    private Item? upgradeItem;
    private Item? catalystItem;

    // A result rolled for an item that already had a merge option, until the player picks one of the two. It is stored
    // (PendingItemManager): the dialog asks for it each time it opens (Info), also after a relog or on another channel.
    private PendingItemResult? Pending => session.PendingItem.Get(PendingItemKind.Merge);

    public ItemMergeManager(GameSession session) {
        this.session = session;
    }

    private void Clear() {
        upgradeItem = null;
        catalystItem = null;
    }

    private Item? Find(long itemUid) {
        return session.Item.Inventory.Get(itemUid) ?? session.Item.Equips.Get(itemUid);
    }

    // The answer to the dialog's request on load.
    public void Info() {
        if (Pending is not { } pending) {
            session.Send(ItemMergePacket.NoPendingChoice());
            return;
        }

        // The notice says the result is deleted if the player goes on: the next merge replaces it (Empower). Until then
        // the item may come back (from the storage, a trade, a buyback) and the choice with it.
        if (session.PendingItem.Held(pending) == null) {
            session.Send(ItemMergePacket.PendingItemMissing(pending.ItemId));
            return;
        }

        session.Send(ItemMergePacket.PendingChoice(pending.ItemId, pending.ItemUid, pending.Roll));
    }

    // Refuses a merge or a choice. The client keeps its dialog waiting for the answer from the request on (its phases 4
    // and 5, in which neither Escape nor the button closes it), and the error is only a notice
    // (UIItemMergeOptionDialog::ShowMergeError, uiitemmergeoptiondialog.cpp:931). The answer of its open follows
    // (FUN_1419d0ef0, :799), which ends the wait: the choice again when one waits, else the start.
    private void Refuse(ItemMergeError error) {
        session.Send(ItemMergePacket.Error(error));
        // The global client has no choice step and no such answer: the error is all it reads.
        if (ClientVersion.IsGms2) {
            return;
        }
        session.Send(Pending is { } pending && session.PendingItem.Held(pending) != null
            ? ItemMergePacket.PendingChoice(pending.ItemId, pending.ItemUid, pending.Roll)
            : ItemMergePacket.NoPendingChoice());
    }

    public void Stage(long itemUid) {
        Clear();

        Item? item = session.Item.Inventory.Get(itemUid);
        if (item == null) {
            item = session.Item.Equips.Get(itemUid);
            if (item == null) {
                // TODO: Error
                return;
            }
        }
        upgradeItem = item;

        IList<Item> inventory = session.Item.Inventory.Filter(candidate => candidate.Metadata.Property.Type == 19);
        session.Send(ItemMergePacket.Stage(Materials(session.ServerTableMetadata.ItemMergeTable, item, inventory)));
        SmithTalk(StagedTalk);
    }

    // The smith's lines: KMS2 sends the script's first event after the staged item's material list and
    // the second after each result (mode 5), without a request from the client.
    public const int StagedTalk = 0;
    public const int ResultTalk = 1;

    private void SmithTalk(int index) {
        if (!session.ScriptMetadata.TryGet(Constant.EmpowermentNpc, out ScriptMetadata? script) ||
            !script.States.TryGetValue(Constants.MergeSmithScriptID, out ScriptState? state)) {
            return;
        }

        ScriptContent? line = SmithLine(state, index, Random.Shared);
        if (line != null) {
            session.Send(NpcTalkPacket.Update(line));
        }
    }

    public static ScriptContent? SmithLine(ScriptState state, int index, Random random) {
        CinematicEventScript[]? events = state.Contents.FirstOrDefault()?.Events;
        if (events == null || index < 0 || index >= events.Length || events[index].Contents.Length == 0) {
            return null;
        }
        return events[index].Contents[random.Next(events[index].Contents.Length)];
    }

    // The materials offered for an item. The client shows the uids of mode 1 as they come
    // (UIItemMergeOptionDialog::FUN_1419d11b0, uiitemmergeoptiondialog.cpp:836) and asks its table by the
    // material's table id, its property param1 (FindMergeData, itemmergeoptiontable.cpp:674), not by the
    // item id. So every inventory item is tried as a material and the table is not walked by item id.
    public static List<long> Materials(ItemMergeTable table, Item item, IEnumerable<Item> inventory) {
        List<long> uids = [];
        foreach (Item material in inventory) {
            if (!material.IsExpired() && MergeSlot(table, item.Metadata, material.Metadata) != null) {
                uids.Add(material.Uid);
            }
        }
        return uids;
    }

    public void SelectCrystal(long itemUid, long crystalUid) {
        if (upgradeItem?.Uid != itemUid) {
            logger.Error("Item Merge upgrade item UID mismatch: {UpgradeItemUid} != {ItemUid}", upgradeItem?.Uid, itemUid);
            return;
        }

        Item? catalyst = session.Item.Inventory.Get(crystalUid);
        if (catalyst == null) {
            return;
        }

        catalystItem = catalyst;

        ItemMergeTable.Entry? mergeSlot = MergeSlot(session.ServerTableMetadata.ItemMergeTable, upgradeItem.Metadata, catalyst.Metadata);
        if (mergeSlot == null) {
            return;
        }

        session.Send(ItemMergePacket.Select(mergeSlot, ItemMerge.CostMultiplier(upgradeItem.Rarity)));
    }

    // The price, the crystal and materials used up and what they bought (the item's new option, or the result that
    // waits for the choice) are stored in one transaction (ItemChange), or none of them. Before, all of it waited for
    // the next session save, and a result that waited was gone with the session.
    public void Empower(long itemUid, long catalystUid) {
        Item item;
        ItemMergeTable.Entry mergeSlot;
        long price;
        IReadOnlyList<(long Uid, int Amount)> take;
        int crystalId;
        lock (session.Item) {
            if (PlanMerge(itemUid, catalystUid) is not { } plan) {
                return;
            }
            (item, mergeSlot, price, take, crystalId) = plan;
        }
        // The price is taken in one step where it was checked, before the store that takes the materials: a take on
        // another thread could leave too little for a take after them. A refused store gives it back unseen (no balance
        // was sent); the balance goes out where the take used to.
        long sends = session.Currency.MesoSends;
        if (!session.Currency.TryTakeMeso(price, notify: false)) {
            Refuse(ItemMergeError.s_item_merge_option_error_lack_meso);
            return;
        }

        PendingItemResult result = PendingItemResult.Merge(item, Roll(mergeSlot, Random.Shared), crystalId);
        // An item that already has a merge option keeps it until the player has seen the new one and
        // picked (the client dialog waits in its choice phase after mode 4).
        // The global client merges in one step: the new option replaces the old one at once.
        bool choice = !ClientVersion.IsGms2 && item.Stats is { HasMergeOption: true };
        // A merge that leaves no choice still ends the one of an item that is gone (Info told the player so).
        if (!ItemChange.Store(session, item, choice ? null : result.PutOn(item), take,
                waiting: (PendingItemKind.Merge, choice ? result : null),
                undo: () => session.Currency.ReturnHeldMeso(price, sends))) {
            Refuse(ItemMergeError.s_item_merge_option_error_unknown);
            return;
        }
        // The window of the global client picks the item again for the next merge (its button resets it after a result),
        // and has no choice step that stops a request sent twice.
        if (ClientVersion.IsGms2) {
            Clear();
        }
        session.Currency.NotifyMeso();

        if (choice) {
            session.Send(ItemMergePacket.Choice(result.Roll));
        } else {
            // KMS2 order: the result, the smith's line, then the trophy update.
            SendMerged(item);
        }
        session.ConditionUpdate(ConditionType.item_merge_success);
    }

    // The checks of a merge, and what it takes; null when it is refused (answered here). Under the bag lock.
    private (Item Item, ItemMergeTable.Entry Slot, long Price, IReadOnlyList<(long Uid, int Amount)> Take, int CrystalId)? PlanMerge(
            long itemUid, long catalystUid) {
        // The error codes are the ones the client's own check gives (UIItemMergeOptionDialog::CheckMerge). A result
        // whose item is gone does not stand in the way: the player went on after the dialog's notice.
        if (Pending is { } pending && session.PendingItem.Held(pending) != null) {
            Refuse(ItemMergeError.s_item_merge_option_error_unknown);
            return null;
        }

        Item? item = Find(itemUid);
        if (upgradeItem?.Uid != itemUid || item == null || !IsFusionable(item)) {
            Refuse(ItemMergeError.s_item_merge_option_error_invalid_mergeitem);
            return null;
        }

        if (catalystItem?.Uid != catalystUid) {
            Refuse(ItemMergeError.s_item_merge_option_error_invalid_material);
            return null;
        }
        // The crystal picked can be gone by now (the last one was used by the request before this one), or locked
        // since it was picked: refuse before the materials are taken.
        Item? heldCatalyst = session.Item.Inventory.Get(catalystUid);
        if (heldCatalyst == null || heldCatalyst.Amount < 1 || !heldCatalyst.IsSpendable()) {
            Refuse(ItemMergeError.s_item_merge_option_error_invalid_material);
            return null;
        }

        ItemMergeTable.Entry? mergeSlot = MergeSlot(session.ServerTableMetadata.ItemMergeTable, item.Metadata, heldCatalyst.Metadata);
        if (mergeSlot == null || mergeSlot.BasicOptions.Count + mergeSlot.SpecialOptions.Count == 0) {
            Refuse(ItemMergeError.s_item_merge_option_error_invalid_material);
            return null;
        }

        int multiplier = ItemMerge.CostMultiplier(item.Rarity);
        long totalMesoCost = mergeSlot.MesoCost * multiplier;
        List<IngredientInfo> ingredients = [];
        foreach (ItemComponent component in mergeSlot.Materials) {
            ingredients.Add(new IngredientInfo(component.Tag, component.Amount * multiplier));
        }
        // The crystal, then the materials beside it (locked and expired stacks do not count, nor the crystal itself if
        // it has a material's tag). Rows naming one tag add up.
        IReadOnlyList<(long Uid, int Amount)> crystal = [(heldCatalyst.Uid, 1)];
        if (session.Item.Inventory.PlanConsume(ingredients, beside: crystal) is not { } materials) {
            Refuse(ItemMergeError.s_item_merge_option_error_lack_material);
            return null;
        }
        return (item, mergeSlot, totalMesoCost, [.. crystal, .. materials], heldCatalyst.Id);
    }

    // The player's pick between the old option and the pending one. Either way the client waits for the
    // result (mode 5) with the item as it is now.
    public void Choose(bool keepNew) {
        if (Pending is not { } pending) {
            Refuse(ItemMergeError.s_item_merge_option_error_unknown);
            return;
        }

        if (session.PendingItem.Held(pending) is not { } item) {
            Refuse(ItemMergeError.s_item_merge_option_error_invalid_mergeitem);
            return;
        }

        if (!keepNew) {
            session.PendingItem.Drop(PendingItemKind.Merge);
        } else if (!ItemChange.Store(session, item, pending.PutOn(item), waiting: (PendingItemKind.Merge, null))) {
            // The item's new option and the end of the choice are one store: refused, the choice still waits.
            Refuse(ItemMergeError.s_item_merge_option_error_unknown);
            return;
        }
        SendMerged(item, changed: keepNew);
    }

    private void SendMerged(Item item, bool changed = true) {
        session.Send(ItemMergePacket.Empower(item));
        SmithTalk(ResultTalk);
        if (changed && session.Item.Equips.Get(item.Uid) != null) {
            session.Stats.Refresh();
        }
    }

    // Client UIItemMergeRevertDialog: a revert item removes the merge option of an item. The checks and
    // their codes are the dialog's own (CheckItem, uiitemmergerevertdialog.cpp:283); the price is the
    // one the dialog shows, by the item's rarity and equip type. The client waits for mode 6.
    // The dialog takes the item from the inventory only (FindItemByUid of the inventory in onOk and in
    // OnItemDropped, uiitemmergerevertdialog.cpp:150 and :234), and the client's mode 6 reader updates
    // the inventory's item only (scenestategame.cpp, OnItemFusion), so an equipped item is no target.
    // Like a merge, its price, the revert item and the item without its option are one store.
    public void Revert(long revertItemUid, long itemUid) {
        Item item;
        lock (session.Item) {
            if (Pending is { } pending && session.PendingItem.Held(pending) != null) {
                session.Send(ItemMergePacket.Error(ItemMergeError.s_item_merge_option_error_unknown));
                return;
            }

            Item? revertItem = session.Item.Inventory.Get(revertItemUid);
            Item? target = RevertTarget(itemUid, uid => session.Item.Inventory.Get(uid));
            ItemMergeError error = CheckRevert(revertItem, target);
            // A locked or expired revert item is not taken.
            if (error == ItemMergeError.ok && revertItem?.IsSpendable() != true) {
                error = ItemMergeError.s_item_merge_option_error_invalid_merge_scroll;
            }
            if (error != ItemMergeError.ok || revertItem == null || target?.Stats == null) {
                session.Send(ItemMergePacket.Error(error == ItemMergeError.ok ? ItemMergeError.s_item_merge_option_error_unknown : error));
                return;
            }
            item = target;
        }

        long price = RevertPrice(item);
        // Taken before the revert item, as the merge's price (see Empower).
        long sends = session.Currency.MesoSends;
        if (!session.Currency.TryTakeMeso(price, notify: false)) {
            session.Send(ItemMergePacket.Error(ItemMergeError.s_item_merge_option_error_lack_meso));
            return;
        }

        Item reverted = item.Clone();
        reverted.Stats!.ClearMergeOption();
        if (!ItemChange.Store(session, item, reverted, [(revertItemUid, 1)], undo: () => session.Currency.ReturnHeldMeso(price, sends))) {
            session.Send(ItemMergePacket.Error(ItemMergeError.s_item_merge_option_error_unknown));
            return;
        }

        session.Currency.NotifyMeso();
        session.Send(ItemMergePacket.Remove(item));
    }

    // The revert's target: an item of the inventory. A uid of an equipped item finds nothing and the
    // check answers with the code of a missing item.
    public static Item? RevertTarget(long itemUid, Func<long, Item?> inventory) {
        return inventory(itemUid);
    }

    // The merge table's row for an item and a material, as the client finds it
    // (CItemMergeOptionTable::FindMergeData and GetMergeData, itemmergeoptiontable.cpp:674 and :434): the
    // material is of property type 19; the part is the item's equip subtype when the material's subtype is 1,
    // else 0; the item's level limit is 50 or more and not above the material's.
    // The row's partLimit list, when the ingest read one, must hold the item's equip subtype.
    // The table id is the material's property param1 (CItemData::GetMergeOptionId, itemdata.cpp:1197). The
    // item parser does not read it; the ingest takes it from the played client's item data when it has that
    // pack (ItemMergeTable.TableIds). Without it the table is asked by the material's item id and the ingest
    // copies the rows of some materials that share one.
    // The data folder's item xml is of another version than the played client's: its merge materials have
    // subtype 21 and 22 where the client's have 1 and 2 (every KR material of both packs: 30 x 21 -> 1,
    // 35 x 22 -> 2). So subtype 21 is asked by part as the client's 1 is, and every other subtype by part 0.
    public static ItemMergeTable.Entry? MergeSlot(ItemMergeTable table, ItemMetadata item, ItemMetadata material) {
        if (material.Property.Type != 19) {
            return null;
        }
        int tableId = table.TableIds != null && table.TableIds.TryGetValue(material.Id, out int id) ? id : material.Id;
        if (!table.Entries.TryGetValue(tableId, out Dictionary<int, ItemMergeTable.Entry>? parts)) {
            return null;
        }
        bool byPart = material.Property.SubType is 1 or 21;
        if (!parts.TryGetValue(byPart ? EquipSubtype(item) : 0, out ItemMergeTable.Entry? entry)) {
            return null;
        }
        if (entry.PartLimit is { Length: > 0 } && !entry.PartLimit.Contains(EquipSubtype(item))) {
            return null;
        }
        if (item.Limit.Level < 50 || item.Limit.Level > material.Limit.Level) {
            return null;
        }
        return entry;
    }

    // CItemData::GetEquipSubtype (itemdata.cpp:509): the item xml's property subtype when the property
    // type is 1, else 0. The client reads both from the item xml (itemdata.cpp:340). The server's item rows
    // come from the data folder's item xml, whose subtype is not the played client's (0 for most equips, 16
    // for some of every kind). In the played client's item data every item of property type 1 with an id of
    // 112xxxxx to 183xxxxx has the subtype id / 100000 - 100, and the ones below 112 have none, so the id
    // gives the client's value.
    public static int EquipSubtype(ItemMetadata metadata) {
        if (metadata.Property.Type != 1) {
            return 0;
        }
        int kind = metadata.Id / 100000;
        return kind is >= 112 and <= 183 ? kind - 100 : 0;
    }

    // ItemModelData::HasGroupType (itemdatastruct.cpp:2087): the first slot named OH answers for LH and
    // RH (and for nothing else); a slot before it that has the asked name answers yes.
    private static bool HasSlot(ItemMetadata metadata, EquipSlot slot) {
        foreach (EquipSlot name in metadata.SlotNames) {
            if (name == EquipSlot.OH) {
                return slot is EquipSlot.RH or EquipSlot.LH;
            }
            if (name == slot) {
                return true;
            }
        }
        return false;
    }

    // CItemData::FUN_14053e410 (itemdata.cpp:1348) with FUN_14053d460 (itemdata.cpp:893): 2 for the
    // equip subtypes 22, 50 to 56 and 80 to 83, and for an item of property type 23 whose slots give
    // both RH and LH; 1 for the others. The revert item's function parameter names the kind it works on.
    public static int RevertSlot(ItemMetadata metadata) {
        if (EquipSubtype(metadata) is 22 or >= 50 and <= 56 or >= 80 and <= 83) {
            return 2;
        }
        if (metadata.Property.Type == 23 && HasSlot(metadata, EquipSlot.RH) && HasSlot(metadata, EquipSlot.LH)) {
            return 2;
        }
        return 1;
    }

    // uiitemmergerevertdialog.cpp:209: the price by the item's rarity and equip subtype.
    public static long RevertPrice(Item item) {
        return Lua.CalcItemMergeRevertMeso(item.Rarity, EquipSubtype(item.Metadata));
    }

    // The client offers only items whose xml says fusionable to the merge dialog
    // (uiitemmergeoptiondialog.cpp:605 and :623) and the revert dialog refuses the others with code 3
    // (uiitemmergerevertdialog.cpp:283). A row without the field (older ingest) is let through.
    public static bool IsFusionable(Item item) {
        return item.Metadata.Property.Fusionable != false;
    }

    public static ItemMergeError CheckRevert(Item? revertItem, Item? item) {
        if (item == null || !IsFusionable(item)) {
            return ItemMergeError.s_item_merge_option_error_invalid_mergeitem;
        }
        if (revertItem?.Metadata.Function?.Type != ItemFunction.ItemMergeRevert) {
            return ItemMergeError.s_item_merge_option_error_invalid_merge_scroll;
        }
        if (revertItem.Rarity != item.Rarity) {
            return ItemMergeError.s_item_merge_option_error_invalid_revert_rank;
        }
        if (item.Stats is not { HasMergeOption: true }) {
            return ItemMergeError.s_item_merge_option_error_invalid_revert_option;
        }
        if (!int.TryParse(revertItem.Metadata.Function.Parameters, out int slot) || slot == 0) {
            return ItemMergeError.s_item_merge_option_error_invalid_merge_scroll;
        }
        if (slot != RevertSlot(item.Metadata)) {
            return ItemMergeError.s_item_merge_option_error_invalid_revert_slot;
        }
        return ItemMergeError.ok;
    }

    // One option of the slot, each as likely as the others, then one of its steps by weight and a value
    // inside the step, both ends included.
    public static MergeRoll Roll(ItemMergeTable.Entry mergeSlot, Random random) {
        int index = random.Next(mergeSlot.BasicOptions.Count + mergeSlot.SpecialOptions.Count);
        if (index < mergeSlot.BasicOptions.Count) {
            (BasicAttribute attribute, ItemMergeTable.Option option) = mergeSlot.BasicOptions.ElementAt(index);
            return new MergeRoll(attribute, SpecialAttribute.None, RollValue(option, random));
        } else {
            (SpecialAttribute attribute, ItemMergeTable.Option option) = mergeSlot.SpecialOptions.ElementAt(index - mergeSlot.BasicOptions.Count);
            return new MergeRoll(null, attribute, RollValue(option, random));
        }
    }

    private static int RollValue(ItemMergeTable.Option option, Random random) {
        int total = 0;
        for (int i = 0; i < option.Values.Length; i++) {
            total += Math.Max(option.Weights[i], 0);
        }
        if (total <= 0) {
            return option.Bounds().Min;
        }

        int pick = random.Next(total);
        for (int i = 0; i < option.Values.Length; i++) {
            pick -= Math.Max(option.Weights[i], 0);
            if (pick < 0) {
                ItemMergeTable.Range<int> step = option.Step(i);
                return random.Next(step.Min, Math.Max(step.Max, step.Min) + 1);
            }
        }
        return option.Bounds().Max;
    }
}
