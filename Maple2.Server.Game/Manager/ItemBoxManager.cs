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
using ILogger = Serilog.ILogger;

namespace Maple2.Server.Game.Manager;

public class ItemBoxManager {
    private readonly GameSession session;
    public int BoxCount { get; private set; }

    private readonly ILogger logger = Log.Logger.ForContext<ItemBoxManager>();

    public ItemBoxManager(GameSession session) {
        this.session = session;
        BoxCount = 0;
    }

    public void Reset() {
        BoxCount = 0;
    }

    // Item id -> tick of the last use, for boxes with a cooldown (the client keeps the same map per item id).
    private readonly Dictionary<int, long> lastUseTicks = new();

    // The client measures the cooldown between its own sends, so a use may arrive a little early here.
    public const int CooldownSlackMs = 250;

    public static bool IsCooldownOver(long lastUseTick, long nowTick, int cooldownSeconds) {
        return nowTick - lastUseTick >= cooldownSeconds * 1000L - CooldownSlackMs;
    }

    // The client tests the cooldown only below GM level 50 (OpenItemBoxLimitedQuantity, unit_140d1ae30 @0x140d25c50):
    // a GM's use is sent at once and not recorded in its map.
    public static bool CooldownApplies(int cooldownSeconds, AdminPermissions permissions) {
        return cooldownSeconds > 0 && AdminLevel.Of(permissions) < AdminLevel.GameMaster;
    }

    public bool TryStartCooldown(int itemId, int cooldownSeconds, long nowTick, AdminPermissions permissions) {
        if (!CooldownApplies(cooldownSeconds, permissions)) {
            return true;
        }
        if (lastUseTicks.TryGetValue(itemId, out long lastUseTick) && !IsCooldownOver(lastUseTick, nowTick, cooldownSeconds)) {
            return false;
        }

        lastUseTicks[itemId] = nowTick;
        return true;
    }

    // Each box opened counts for the openItemBox condition, with the box's item id as the code (quest 80020127
    // lists the Lucky Box 20302745).
    private ItemBoxError Counted(Item item, Func<ItemBoxError> open) {
        BoxCount = 0;
        ItemBoxError error;
        try {
            error = open();
        } catch (Exception ex) {
            // The boxes opened before it are stored and count below, and the caller answers: the multi-open dialog waits
            // for its answer. Before, no answer went out, and the next open's count held these boxes too.
            logger.Error(ex, "Item box {ItemId} of {CharacterId} threw after {Count} opened", item.Id, session.CharacterId, BoxCount);
            error = ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }
        if (BoxCount > 0) {
            session.ConditionUpdate(ConditionType.openItemBox, counter: BoxCount, codeLong: item.Id);
        }
        return error;
    }

    // selection: a select box's picked rows as the client sends them (ItemBoxRules.ParseSelection).
    public ItemBoxError Open(Item item, int count = 1, string selection = "") => Counted(item, () => OpenBox(item, count, selection));

    private ItemBoxError OpenBox(Item item, int count, string selection) {
        if (string.IsNullOrEmpty(item.Metadata.Function?.Parameters)) {
            logger.Error("Item {ItemId} has no parameters for item box function", item.Id);
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }
        if (item.Type.IsTranscendenceCrystal) {
            Dictionary<string, string> parameters = XmlParseUtil.GetParameters(item.Metadata.Function.Parameters);
            if (parameters.Count < 4) {
                logger.Error("Invalid parameters for item box: {ItemId}", item.Id);
                return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
            }
            if (!parameters.TryGetValue("globalDropBoxId", out string? globalDropBoxIdStr) || !int.TryParse(globalDropBoxIdStr, out int globalDropBoxId)) {
                globalDropBoxId = 0;
            }

            if (!parameters.TryGetValue("individualDropBoxId", out string? individualDropBoxIdStr) || !int.TryParse(individualDropBoxIdStr, out int individualDropBoxId)) {
                individualDropBoxId = 0;
            }
            return OpenItemBox(item, globalDropBoxId, 0, 0, individualDropBoxId, 1, count);
        }
        // The other OpenItemBox parameter shape, an xml list (20301055, 20301056, 20301303, 20301304): its drop boxes
        // and an additional effect the opening adds. The comma parse reads it as all zero, which refused the box.
        if (item.Metadata.Function.Type == ItemFunction.OpenItemBox && item.Metadata.Function.Parameters.TrimStart().StartsWith('<')) {
            Dictionary<string, string> parameters = XmlParseUtil.GetParameters(item.Metadata.Function.Parameters);
            int Value(string key) => parameters.TryGetValue(key, out string? text) && int.TryParse(text, out int value) ? value : 0;
            return OpenItemBox(item, Value("globalDropBoxId"), 0, 0, Value("individualDropBoxId"), 1, count,
                Value("additionalEffectId"), (short) Math.Max(1, Value("additionalEffectLevel")));
        }
        if (item.Metadata.Function.Type == ItemFunction.OpenItemBoxLimitedQuantity) {
            Dictionary<string, string> parameters = XmlParseUtil.GetParameters(item.Metadata.Function.Parameters);
            if (!parameters.TryGetValue("individualDropBoxId", out string? boxIdStr) || !int.TryParse(boxIdStr, out int boxId)) {
                logger.Error("Invalid parameters for item box: {ItemId}", item.Id);
                return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
            }
            return OpenItemBox(item, 0, 0, 0, boxId, 1, count);
        }
        // The client's own parse of the parameters: empty parts skipped, a missing value 0 (20301130 is "1,,330001622").
        int[] itemBoxParams = ItemBoxRules.FunctionArgs(item.Metadata.Function.Parameters);
        int Arg(int index, int fallback = 0) => ItemBoxRules.Arg(itemBoxParams, index, fallback);
        return item.Metadata.Function?.Type switch {
            ItemFunction.SelectItemBox => SelectItemBox(item, Arg(0), Arg(1), selection, count),
            ItemFunction.OpenItemBox => OpenItemBox(item, Arg(0), Arg(1), Arg(2), Arg(3), Arg(4, 1), count),
            ItemFunction.OpenItemBoxWithKey => OpenItemBoxWithKey(item, Arg(0), Arg(1), Arg(2), Arg(5), count),
            ItemFunction.OpenGachaBox => OpenGachaBox(item, Arg(0), Arg(1), count),
            _ => LogAndReturnError(item.Metadata.Function?.Type.ToString()),
        };
    }

    // Currency, medals and furnishings do not become an inventory item (no target), so there is nothing to link.
    public static bool ShouldAnnounce(Item newItem, Item? target) {
        return newItem.AnnounceOnOpen && target is { Uid: > 0 };
    }

    // A box, key or capsule is taken and what it held is given in one transaction (StoredGift): both are stored, or
    // nothing is taken. Before, the take had a store of its own and each item got its row after it, so a crash or a
    // failed write in between lost the items with the box gone. The items are rolled before the take for that. Null when
    // nothing was taken. The item box meso rate (SpecialAttribute.ItemBoxRewardMeso) raises the mesos a box gives.
    private StoredGift? Take(IReadOnlyList<(long Uid, int Amount)>? plan, IReadOnlyList<Item> items, Action? undo = null) {
        if (plan == null || plan.Count == 0) {
            undo?.Invoke();
            return null;
        }
        foreach (Item item in items.Where(item => item.IsMeso())) {
            item.Amount = KillRate.Apply(item.Amount, session.Player.Stats.Values[SpecialAttribute.ItemBoxRewardMeso].Multiplier());
        }
        return StoredGift.Store(session, items, plan, undo: undo);
    }

    private IReadOnlyList<(long Uid, int Amount)>? Plan(params IngredientInfo[] ingredients) => session.Item.Inventory.PlanConsume(ingredients);

    private IReadOnlyList<(long Uid, int Amount)>? Plan(IReadOnlyList<ItemComponent> components) => session.Item.Inventory.PlanItemComponents(components);

    // Puts a taken box's items into the bag. A drop row with isAnnounce is announced to the world with the box's name
    // and a link to the inventory item that took it; an item that goes to the mail instead is not announced. False
    // when an item went by mail: the client gets the full bag's text.
    private bool Give(Item box, StoredGift gift) {
        bool mailed = false;
        var seen = new HashSet<Item>(ReferenceEqualityComparer.Instance);
        gift.HandEach((newItem, holder, byMail) => {
            mailed |= byMail;
            if (!byMail && seen.Add(newItem) && ShouldAnnounce(newItem, holder)) {
                ChatUtil.SendItemBoxAnnouncement(session, holder, box.Id);
            }
        });
        if (mailed) {
            session.Send(ItemInventoryPacket.Error(ItemInventoryError.s_err_inventory));
        }
        return !mailed;
    }

    private ItemBoxError LogAndReturnError(string? type) {
        logger.Error("Invalid box type: {Type}", type);
        return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
    }

    public ItemBoxError OpenLulluBox(Item item, int count = 1, bool autoPay = false) =>
        Counted(item, () => OpenLulluBoxes(item, count, autoPay));

    private ItemBoxError OpenLulluBoxes(Item item, int count, bool autoPay) {
        if (session.Field is null) return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;

        Dictionary<string, string> parameters = XmlParseUtil.GetParameters(item.Metadata.Function?.Parameters);

        // Get common dropbox
        if (!int.TryParse(parameters["commonBoxId"], out int commonBoxId)) {
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }

        // Get uncommon dropbox
        if (!int.TryParse(parameters["unCommonBoxId"], out int unCommonBoxId)) {
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }

        var boxIngredient = new IngredientInfo(Enum.Parse<ItemTag>(parameters["boxItemTag"]), 1);
        var keyIngredient = new IngredientInfo(Enum.Parse<ItemTag>(parameters["keyItemTag"]), 1);
        int.TryParse(parameters.GetValueOrDefault("boxPrice"), out int mesoCost);
        mesoCost = Math.Max(mesoCost, 0);
        var totalItems = new List<Item>();
        ItemBoxError error = ItemBoxError.ok;
        for (int startCount = 0; startCount < count; startCount++) {
            // Nothing is taken unless the key and the box (or its price) are all there and the roll gave items.
            int keys = (int) Math.Min(session.Item.Inventory.SpendableCount(keyIngredient.Tag), int.MaxValue);
            int boxes = (int) Math.Min(session.Item.Inventory.SpendableCount(boxIngredient.Tag), int.MaxValue);
            ItemBoxRules.LuluPay pay = ItemBoxRules.LuluPayment(keys, boxes, autoPay, session.Currency.Meso, mesoCost);
            if (pay == ItemBoxRules.LuluPay.None) {
                error = ItemBoxError.s_err_cannot_open_multi_itembox_inventory;
                break;
            }

            // common dropbox items
            ICollection<Item> items = session.Field.ItemDrop.GetIndividualDropItems(session, session.Player.Value.Character.Level, unCommonBoxId);

            // uncommon dropbox items
            items = items.Concat(session.Field.ItemDrop.GetIndividualDropItems(session, session.Player.Value.Character.Level, commonBoxId)).ToList();
            if (items.Count == 0) {
                error = ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
                break;
            }

            // The key and the box are taken in one step (both are tested before either is taken), so a box that
            // cannot be taken leaves the key and gives nothing.
            // A box bought for mesos: the price is taken before the key, without a packet, and given back when the
            // key cannot be taken. A take on another thread while the key leaves (its packet is sent) cannot leave
            // the key gone with the box unpaid.
            bool boxPaid = pay != ItemBoxRules.LuluPay.Meso;
            if (!boxPaid && !session.Currency.TryTakeMeso(mesoCost, notify: false)) {
                error = ItemBoxError.s_err_cannot_open_multi_itembox_inventory;
                break;
            }
            // A key and a box of the same tag add up to two of it. The price is stored with the take (the purchase save
            // stores the currency).
            // The script shows the amounts as rolled (before the meso rate).
            List<Item> shown = items.Select(newItem => newItem.Clone()).ToList();
            StoredGift? gift = Take(boxPaid ? Plan(keyIngredient, boxIngredient) : Plan(keyIngredient), items.ToList(),
                undo: boxPaid ? null : () => session.Currency.ReturnMeso(mesoCost, notify: false));
            if (gift == null) {
                error = ItemBoxError.s_err_cannot_open_multi_itembox_inventory;
                break;
            }
            if (!boxPaid) {
                session.Currency.NotifyMeso();
            }

            totalItems.AddRange(shown);
            Give(item, gift);
            BoxCount++;
        }

        // The boxes opened before a stop still show their items.
        if (totalItems.Count > 0 || error == ItemBoxError.ok) {
            session.Send(ItemScriptPacket.LulluBox(totalItems));
        }
        return error;
    }

    public ItemBoxError OpenLulluBoxSimple(Item item, int count = 1) => Counted(item, () => OpenLulluBoxesSimple(item, count));

    private ItemBoxError OpenLulluBoxesSimple(Item item, int count) {
        if (session.Field is null) return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        Dictionary<string, string> parameters = XmlParseUtil.GetParameters(item.Metadata.Function?.Parameters);

        if (!int.TryParse(parameters["commonBoxId"], out int commonBoxId)) {
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }

        if (!session.ServerTableMetadata.IndividualDropItemTable.Entries.TryGetValue(commonBoxId, out IDictionary<int, IndividualDropItemTable.Entry>? entryDict)) {
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }

        if (entryDict.Count == 0) {
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }

        var keyItemTag = new IngredientInfo(Enum.Parse<ItemTag>(parameters["keyItemTag"]), 1);
        var totalItems = new List<Item>();
        ItemBoxError error = ItemBoxError.ok;
        for (int startCount = 0; startCount < count; startCount++) {
            if (session.Item.Inventory.SpendableCount(keyItemTag.Tag) < 1) {
                error = ItemBoxError.s_err_cannot_open_multi_itembox_inventory;
                break;
            }

            // common dropbox items; the key is taken only when the roll gave items
            ICollection<Item> items = session.Field.ItemDrop.GetIndividualDropItems(session, session.Player.Value.Character.Level, commonBoxId);
            if (items.Count == 0) {
                error = ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
                break;
            }

            List<Item> shown = items.Select(newItem => newItem.Clone()).ToList();
            StoredGift? gift = Take(Plan(keyItemTag), items.ToList());
            if (gift == null) {
                error = ItemBoxError.s_err_cannot_open_multi_itembox_inventory;
                break;
            }

            totalItems.AddRange(shown);
            Give(item, gift);
            BoxCount++;
        }

        // The boxes opened before a stop still show their items.
        if (totalItems.Count > 0 || error == ItemBoxError.ok) {
            session.Send(ItemScriptPacket.LulluBox(totalItems));
        }
        return error;
    }

    // UIItemPetBoxDialog: each open takes one item with the tag of the xml parameter itemTag and rolls the boxes of
    // unCommonBoxId (the list the dialog previews as special) and, when present, commonBoxId.
    public ItemBoxError OpenPetBox(Item item, int count = 1) => Counted(item, () => OpenPetBoxes(item, count));

    private ItemBoxError OpenPetBoxes(Item item, int count) {
        if (session.Field is null) return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        Dictionary<string, string> parameters = XmlParseUtil.GetParameters(item.Metadata.Function?.Parameters);
        if (!parameters.TryGetValue("itemTag", out string? tagName) || !Enum.TryParse(tagName, out ItemTag tag) || tag == ItemTag.None) {
            logger.Error("Invalid parameters for pet box: {ItemId}", item.Id);
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }

        int[] unCommonBoxIds = ItemUseParameters.ParseIntArray(parameters.GetValueOrDefault("unCommonBoxId"));
        int[] commonBoxIds = ItemUseParameters.ParseIntArray(parameters.GetValueOrDefault("commonBoxId"));
        if (unCommonBoxIds.Length + commonBoxIds.Length == 0) {
            logger.Error("Invalid parameters for pet box: {ItemId}", item.Id);
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }

        var ingredient = new IngredientInfo(tag, 1);
        var results = new List<(Item Item, bool Special)>();
        for (int i = 0; i < count; i++) {
            IReadOnlyList<(long Uid, int Amount)>? plan = Plan(ingredient);
            if (plan == null) {
                break;
            }

            var rolled = new List<(Item Item, bool Special)>();
            foreach (int boxId in unCommonBoxIds) {
                foreach (Item newItem in session.Field.ItemDrop.GetIndividualDropItems(session, session.Player.Value.Character.Level, boxId)) {
                    rolled.Add((newItem, true));
                }
            }
            foreach (int boxId in commonBoxIds) {
                foreach (Item newItem in session.Field.ItemDrop.GetIndividualDropItems(session, session.Player.Value.Character.Level, boxId)) {
                    rolled.Add((newItem, false));
                }
            }
            StoredGift? gift = Take(plan, rolled.Select(entry => entry.Item).ToList());
            if (gift == null) {
                break;
            }
            results.AddRange(rolled);
            Give(item, gift);
            BoxCount++;
        }

        // The dialog waits for this packet before it takes another click, so it is sent for an empty result too.
        session.Send(ItemScriptPacket.PetBox(results));
        return BoxCount > 0 ? ItemBoxError.ok : ItemBoxError.s_err_cannot_open_multi_itembox_inventory;
    }

    // The parameters are the select count and the individual drop box id; the client lists the box's rows and sends
    // the picked ones (ItemDropManager.SelectBoxRows).
    private ItemBoxError SelectItemBox(Item item, int selectCount, int boxId, string selection, int count = 1) {
        if (session.Field is null) return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        int[]? rows = ItemBoxRules.ParseSelection(selection, selectCount);
        if (rows == null) {
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }
        // check if box count is enough to open
        if (session.Item.Inventory.Find(item.Id, item.Rarity).Sum(box => box.Amount) < 1) {
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }

        if (!session.ServerTableMetadata.IndividualDropItemTable.Entries.TryGetValue(boxId, out IDictionary<int, IndividualDropItemTable.Entry>? boxEntry)) {
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }

        if (boxEntry.Count == 0) {
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }

        var error = ItemBoxError.ok;
        var ingredient = new ItemComponent(item.Id, item.Rarity, 1, ItemTag.None);
        for (int startCount = 0; startCount < count; startCount++) {
            ICollection<Item> itemList = session.Field.ItemDrop.GetSelectBoxItems(session, boxId, rows);
            if (itemList.Count == 0) {
                return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
            }
            StoredGift? gift = Take(Plan([ingredient]), itemList.ToList());
            if (gift == null) {
                return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
            }
            if (!Give(item, gift)) {
                error = ItemBoxError.s_err_cannot_open_multi_itembox_inventory;
            }
            BoxCount++;
            if (error != ItemBoxError.ok) {
                return error;
            }
        }
        return error;
    }

    // The box item ids whose missing individual drop box was logged.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> MissingBoxLogged = new();

    // The groups of an individual drop box that hold an item, 0 for a box the data lacks. A group whose items are all
    // another region's is stored without any (226 boxes of the GMS2 data have only such groups) and gives nothing.
    public static int IndividualGroups(IndividualDropItemTable table, int boxId) =>
        table.Entries.TryGetValue(boxId, out IDictionary<int, IndividualDropItemTable.Entry>? groups) ? groups.Values.Count(group => group.Items.Count > 0) : 0;

    // An OpenItemBox gives something: its individual box's groups, its global box's groups or its fixed item.
    public static bool OpenItemBoxGives(int individualRows, int globalGroups, bool fixedItem) =>
        individualRows > 0 || globalGroups > 0 || fixedItem;

    // A box item that opens to nothing whatever its opener does: the drop box it names holds no item in the data and it
    // has no fixed item (127 of the 1446 KR exchange scrolls and 109 of the 1352 of the GMS2 data make such a box, its
    // rows being another region's). Its opening is refused, so it must not be sold for materials. An item that is no box, or a box of another function, is not judged.
    public static bool GivesNothing(ItemMetadata box, ServerTableMetadataStorage tables, ItemMetadataStorage items) {
        if (box.Function is not { } function || string.IsNullOrWhiteSpace(function.Parameters)) {
            return false;
        }

        int globalBox = 0, individualBox, fixedItem = 0;
        if (function.Type == ItemFunction.OpenItemBoxLimitedQuantity
            || function.Type == ItemFunction.OpenItemBox && function.Parameters.TrimStart().StartsWith('<')) {
            Dictionary<string, string> parameters = XmlParseUtil.GetParameters(function.Parameters);
            int Value(string key) => parameters.TryGetValue(key, out string? text) && int.TryParse(text, out int value) ? value : 0;
            individualBox = Value("individualDropBoxId");
            globalBox = function.Type == ItemFunction.OpenItemBox ? Value("globalDropBoxId") : 0;
        } else {
            int[] args = ItemBoxRules.FunctionArgs(function.Parameters);
            switch (function.Type) {
                case ItemFunction.OpenItemBox:
                    (globalBox, fixedItem, individualBox) = (ItemBoxRules.Arg(args, 0, 0), ItemBoxRules.Arg(args, 2, 0), ItemBoxRules.Arg(args, 3, 0));
                    break;
                case ItemFunction.SelectItemBox:
                    individualBox = ItemBoxRules.Arg(args, 1, 0);
                    break;
                case ItemFunction.OpenItemBoxWithKey:
                    // Its opening needs the drop box's rows, also with a fixed item.
                    individualBox = ItemBoxRules.Arg(args, 5, 0);
                    break;
                default:
                    return false;
            }
        }

        int rows = IndividualGroups(tables.IndividualDropItemTable, individualBox);
        int groups = 0;
        if (globalBox > 0) {
            // A global box the data lacks refuses the opening, whatever else the box names.
            if (!tables.GlobalDropItemBoxTable.DropGroups.TryGetValue(globalBox, out Dictionary<int, IList<GlobalDropItemBoxTable.Group>>? dropGroups)) {
                return true;
            }
            groups = dropGroups.Count;
        }
        return !OpenItemBoxGives(rows, groups, fixedItem > 0 && items.TryGet(fixedItem, out ItemMetadata? metadata) && PlayedClientItems.CanCreate(metadata));
    }

    private ItemBoxError OpenItemBox(Item item, int globalDropBoxId, int unknownId, int itemId, int individualDropBoxId, int itemRequiredAmount, int count = 1,
            int effectId = 0, short effectLevel = 1) {
        if (session.Field is null) return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        // unknownId is treated as a bool. if 1 = receive one item from each drop group, if 0 = receive all items from one drop group.
        // There are occasions where this number is higher than 1. No idea what it is as it's not a globaldropBoxId

        if (itemRequiredAmount > -1 && session.Item.Inventory.Find(item.Id, item.Rarity).Sum(box => box.Amount) < itemRequiredAmount) {
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }

        // Verify the box gives something before consuming items. A box of a fixed item alone ("0,1,30000303,0", the
        // individual box 0) has no individual table row; it was refused before its item was given.
        // A nonzero individual box the data lacks also counts as empty (the client never reads the parameters), logged
        // once per box item.
        int individualCount = IndividualGroups(session.ServerTableMetadata.IndividualDropItemTable, individualDropBoxId);
        if (individualDropBoxId != 0 && !session.ServerTableMetadata.IndividualDropItemTable.Entries.ContainsKey(individualDropBoxId)
                && MissingBoxLogged.TryAdd(item.Id, 0)) {
            logger.Warning("Item box {ItemId} names individual drop box {BoxId}, which the data does not have", item.Id, individualDropBoxId);
        }

        Dictionary<int, IList<GlobalDropItemBoxTable.Group>>? globalDropEntries = [];
        if (globalDropBoxId > 0 && !session.ServerTableMetadata.GlobalDropItemBoxTable.DropGroups.TryGetValue(globalDropBoxId, out globalDropEntries)) {
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }

        bool fixedItem = itemId > 0 && session.ItemMetadata.TryGet(itemId, out ItemMetadata? fixedMetadata) && PlayedClientItems.CanCreate(fixedMetadata);
        if (!OpenItemBoxGives(individualCount, globalDropEntries.Count, fixedItem)) {
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }

        var error = ItemBoxError.ok;
        var ingredient = new ItemComponent(item.Id, item.Rarity, itemRequiredAmount, ItemTag.None);
        for (int startCount = 0; startCount < count; startCount++) {
            IReadOnlyList<(long Uid, int Amount)>? plan = Plan([ingredient]);
            if (plan == null) {
                return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
            }

            // The item box special effects held (type 8) open a box of their item ids a second time, the box not
            // taken again.
            List<SpecialEffectMetadata> again = session.Buffs.RollSpecialEffects(SpecialEffectRules.ItemBoxAgain,
                effect => SpecialEffectRules.ItemBoxApplies(effect, item.Id));
            var items = new List<Item>();
            for (int round = 0; round < 1 + again.Count; round++) {
                if (itemId > 0) {
                    // A fixed item that cannot be made does not cost the box its roll (it was skipped with the box taken).
                    Item? newItem = session.Field.ItemDrop.CreateItem(itemId, item.Metadata.Option?.ConstantId ?? 1);
                    if (newItem != null) {
                        items.Add(newItem);
                    }
                }

                // The global box's rows are banded by level (the mission level-up box 30003: a potion or voucher per
                // 10 levels): the opener's level, as the other global drops pass their source's.
                items.AddRange(session.Field.ItemDrop.GetGlobalDropItems(globalDropBoxId, session.Player.Value.Character.Level, session));
                items.AddRange(session.Field.ItemDrop.GetIndividualDropItems(session, session.Player.Value.Character.Level, individualDropBoxId));
            }

            StoredGift? gift = Take(plan, items);
            if (gift == null) {
                return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
            }
            if (effectId > 0) {
                session.Player.Buffs.AddBuff(session.Player, session.Player, effectId, effectLevel, session.Field.FieldTick, notifyField: true);
            }
            session.Buffs.NotifySpecialEffects(again);
            if (!Give(item, gift)) {
                error = ItemBoxError.s_err_cannot_open_multi_itembox_inventory;
            }
            BoxCount++;
            if (error != ItemBoxError.ok) {
                return error;
            }
        }
        return error;
    }

    private ItemBoxError OpenItemBoxWithKey(Item item, int keyItemId, int keyAmountRequired, int itemId, int boxId, int count = 1) {
        if (session.Field is null) return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        if (keyItemId == 0) {
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }

        // check for keys
        if (session.Item.Inventory.Find(keyItemId).Sum(requiredItem => requiredItem.Amount) < keyAmountRequired) {
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }

        // Check if the boxId is in the drop table
        if (IndividualGroups(session.ServerTableMetadata.IndividualDropItemTable, boxId) == 0) {
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }

        var ingredients = new List<ItemComponent> {
            new ItemComponent(item.Id, item.Rarity, 1, ItemTag.None),
            new ItemComponent(keyItemId, -1, keyAmountRequired, ItemTag.None),
        };
        for (int startCount = 0; startCount < count; startCount++) {
            IReadOnlyList<(long Uid, int Amount)>? plan = Plan(ingredients);
            if (plan == null) {
                return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
            }

            var items = new List<Item>();
            if (itemId > 0 && session.Field.ItemDrop.CreateItem(itemId, item.Metadata.Option?.ConstantId ?? 1) is { } fixedItem) {
                items.Add(fixedItem);
            }
            // Each box opened is rolled on its own (the roll was made once and its items given for every box).
            items.AddRange(session.Field.ItemDrop.GetIndividualDropItems(session, session.Player.Value.Character.Level, boxId));

            StoredGift? gift = Take(plan, items);
            if (gift == null) {
                return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
            }
            Give(item, gift);
            BoxCount++;
        }
        return ItemBoxError.ok;
    }

    // While GachaCapsuleMachine (id 266, 0x10a) is on, the client opens a capsule only while the bag also holds as many
    // of the machine item (the function's second parameter, when not 0) as capsules it opens: 1, or 10 for a multi open
    // (UIItemGachaBoxDialog::FUN_140c41700, uiitemgachaboxdialog.cpp:358, s_itemgacha_dialog_not_enough_capsulemachine).
    // The server refuses an open short of them; the machines are not taken, as the client source shows no take.
    public const string CapsuleMachineFeature = "GachaCapsuleMachine";

    private ItemBoxError OpenGachaBox(Item item, int gachaInfoId, int machineId, int count) {
        var totalItems = new List<Item>();
        try {
            return OpenGachaBox(item, gachaInfoId, machineId, count, totalItems);
        } finally {
            // Each use is answered: the client's machine has started and waits for this packet
            // (UIItemGachaBoxDialog::vfunc_79). The capsules opened before a stop show their items; an open that gave
            // nothing answers with an empty list. Before, a refused one left the machine rolling.
            session.Send(ItemScriptPacket.Gacha(totalItems));
        }
    }

    private ItemBoxError OpenGachaBox(Item item, int gachaInfoId, int machineId, int count, List<Item> totalItems) {
        if (session.Field is null) return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        if (machineId != 0 && session.ServerTableMetadata.FeatureTable.IsOn(CapsuleMachineFeature)
                           && session.Item.Inventory.Find(machineId).Sum(machine => machine.Amount) < count) {
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }
        // Check if the gachaInfoId is in the drop table
        if (!session.TableMetadata.GachaInfoTable.Entries.TryGetValue(gachaInfoId, out GachaInfoTable.Entry? gachaEntry)) {
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }

        if (!session.ServerTableMetadata.IndividualDropItemTable.Entries.TryGetValue(gachaEntry.DropBoxId, out IDictionary<int, IndividualDropItemTable.Entry>? entryDict)) {
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }

        if (entryDict.Count == 0) {
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }

        // The client opens one capsule, or ten with "multi", only while the bag holds that many of the item
        // (UIItemGachaBoxDialog::FUN_140c41700, uiitemgachaboxdialog.cpp:333, s_itemgacha_dialog_not_enough_item_shop_link),
        // counted as the client counts them (FUN_140a5f180 with rarity 0: every stack of the id, locked ones too).
        // Checked before the first capsule: a multi open with fewer than ten held opened them and then stopped. Past it,
        // the opens below spend only spendable capsules and stop at a shortfall, as before (9 spendable and 1 locked).
        if (session.Item.Inventory.Find(item.Id).Sum(box => (long) box.Amount) < count) {
            return ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
        }

        var ingredient = new ItemComponent(item.Id, item.Rarity, 1, ItemTag.None);
        ItemBoxError error = ItemBoxError.ok;
        for (int startCount = 0; startCount < count; startCount++) {
            IReadOnlyList<(long Uid, int Amount)>? plan = Plan([ingredient]);
            if (plan == null) {
                error = ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
                break;
            }

            List<Item> items = session.Field.ItemDrop.GetIndividualDropItems(session, session.Player.Value.Character.Level, gachaEntry.DropBoxId).ToList();
            foreach (Item createdItem in items) {
                createdItem.GachaDismantleId = gachaInfoId;
            }
            List<Item> shown = items.Select(createdItem => createdItem.Clone()).ToList();
            StoredGift? gift = Take(plan, items);
            if (gift == null) {
                error = ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail;
                break;
            }
            totalItems.AddRange(shown);
            Give(item, gift);
            BoxCount++;
        }
        return error;
    }
}
