using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.LuaFunctions;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.PacketHandlers;

public class ItemDismantleHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.ItemDismantle;

    private enum Command : byte {
        Interface = 0,
        Stage = 1,
        Remove = 2,
        Confirm = 3,
        AutoAdd = 6,
    }

    // The dialog type the client's UIItemBreakDonationDialog opens with (its ctor sets m_1c0 = 2): the Green Hoods
    // donation box (interact 10001313, whose Ui page is this dialog).
    private const byte DONATION_TYPE = 2;
    public const string DonationDialog = "ItemBreakDonationDialog";

    private const int ONYX_ID = 40100023;
    private const int CHAOS_ONYX_ID = 40100024;

    // The item a tag pays out as, from the tag rows of the client's table/itemdata.xml (CItemDataTable::LoadTagItemIds).
    private static readonly Dictionary<string, int> TagItemIds = new() {
        ["SkinCrystal"] = 40100027,
        ["CrystalPiece"] = 40100001,
    };

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required ItemMetadataStorage ItemMetadata { private get; init; }
    public required TableMetadataStorage TableMetadata { private get; init; }
    // ReSharper restore All
    #endregion

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.Interface:
                HandleInterface(session, packet);
                return;
            case Command.Stage:
                HandleStage(session, packet);
                return;
            case Command.Remove:
                HandleRemove(session, packet);
                return;
            case Command.Confirm:
                HandleConfirm(session);
                return;
            case Command.AutoAdd:
                HandleAutoAdd(session, packet);
                return;
        }
    }

    private void HandleInterface(GameSession session, IByteReader packet) {
        byte type = packet.ReadByte();
        // The donation dialog opens only from the donation box (InteractObjectHandler sets DonationBoxUsed); a type 2
        // open without it is taken as a close.
        if (type == DONATION_TYPE && !session.DonationBoxUsed) {
            type = 0;
        }
        if (type == DONATION_TYPE) {
            session.DonationBoxUsed = false;
        }
        session.DismantleType = type;
        session.DismantleOpened = session.DismantleType != 0;
        Array.Clear(session.DismantleStaging);
    }

    private void HandleStage(GameSession session, IByteReader packet) {
        if (!session.DismantleOpened) {
            return;
        }

        packet.ReadInt(); // -1
        long itemUid = packet.ReadLong();
        int amount = packet.ReadInt();
        Item? item = session.Item.Inventory.Get(itemUid);
        if (item == null) {
            return;
        }
        if (InventoryManager.PetBagHasItems(item)) {
            session.Send(ItemInventoryPacket.Error(ItemInventoryError.s_err_cannot_destroy_petitem_hasitem));
            return;
        }
        if (!CanBreak(session, item)) {
            return;
        }
        if (!DismantleRules.CanStage(amount, item.Amount, item.IsLockedOrUnlocking(), itemUid, session.Pet?.Pet.Uid ?? 0)) {
            return;
        }
        if (session.DismantleType == DONATION_TYPE && !CanDonate(session, item)) {
            return;
        }

        // A staged item is staged once: the check runs over every slot, since a removed item leaves an
        // empty slot before the later ones.
        if (session.DismantleStaging.Any(staged => staged.Uid == itemUid)) {
            return;
        }

        for (short slot = 0; slot < session.DismantleStaging.Length; slot++) {
            if (session.DismantleStaging[slot] != default) {
                continue;
            }

            session.DismantleStaging[slot] = (item.Uid, amount);
            session.Send(ItemDismantlePacket.Stage(itemUid, slot, amount));
            break;
        }

        SendPreview(session);
    }

    private void HandleRemove(GameSession session, IByteReader packet) {
        if (!session.DismantleOpened) {
            return;
        }

        long itemUid = packet.ReadLong();
        for (short slot = 0; slot < session.DismantleStaging.Length; slot++) {
            if (session.DismantleStaging[slot].Uid != itemUid) {
                continue;
            }

            session.DismantleStaging[slot] = default;
            session.Send(ItemDismantlePacket.Remove(itemUid));
            break;
        }

        SendPreview(session);
    }

    // The preview (client mode 5) goes only to UIItemBreakDialog (CItemBreakManager::OnItemDismantlePacket), and
    // a donation gives nothing back, so the donation box gets none.
    private void SendPreview(GameSession session) {
        if (session.DismantleType == DONATION_TYPE) {
            return;
        }
        session.Send(ItemDismantlePacket.Preview(GetRewards(session)));
    }

    public const string SkinBreakFeature = "SkinBreak";

    // CItemBreakManager::CanBreakItem's item test (DismantleRules.Breakable) with the item's facts.
    private static bool Breakable(GameSession session, Item item) =>
        DismantleRules.Breakable(item.Metadata.Limit.EnableBreak, item.Transfer?.DisableBreak == true, item.GachaDismantleId,
            item.Metadata.Limit.RequirePcBang, item.Metadata.Property.SkinType != 0,
            session.ServerTableMetadata.FeatureTable.IsOn(SkinBreakFeature),
            !string.IsNullOrEmpty(item.Metadata.Mesh) && item.Socket is { UnlockSlots: 0 });

    // CItemBreakManager::TryAddItem's tests past the lock and the stage: a gemstone in one of the sockets refuses any
    // item (CItemSocket::CheckGemsBreakable, s_itembreak_usedgemstone_item, before CanBreakItem), then CanBreakItem
    // (Breakable, and HasBreakReward for an item that is not a gacha's). The dismantle took the gems with the item, and
    // an item with no reward for nothing. A pet whose bag holds items is refused too (the client does not test it; its
    // bag's rows would be left with no pet). The stage, the auto-add and the confirm all test it.
    private bool CanBreak(GameSession session, Item item) =>
        !HasGem(item) && Breakable(session, item) && HasBreakReward(item) && !InventoryManager.PetBagHasItems(item);

    private static bool HasGem(Item item) => item.Socket?.Sockets.Any(gem => gem != null && gem.ItemId != 0) == true;

    // CItemBreakManager::HasBreakReward: an item with no skin type has a reward (gear gives onyx); an outfit needs
    // a non-empty break table row or a count above 0 from the script's calcMeratSkinItemBreakReward (CLua adds count
    // rows whatever their amount; skin type 99 passes with an amount of 0). A gacha's item passes before it
    // (CanBreakItem's FUN_140531510).
    private bool HasBreakReward(Item item) {
        if (item.GachaDismantleId != 0 || item.Metadata.Property.SkinType == 0) {
            return true;
        }
        if (TableMetadata.ItemBreakTable.Entries.TryGetValue(item.Id, out IReadOnlyList<ItemBreakTable.Ingredient>? ingredients) && ingredients.Count > 0) {
            return true;
        }
        (_, int count, _, _, _) = Lua.CalcMeratSkinItemBreakReward(
            (ushort) item.Metadata.Limit.Level, item.Rarity, 0, item.Metadata.Property.SkinType);
        return count > 0;
    }

    private static bool CanDonate(GameSession session, Item item) {
        return DismantleRules.CanDonate(
            Breakable(session, item),
            item.Metadata.Property.Type, item.Metadata.Property.SkinType);
    }

    // The staged items are taken in one transaction before any reward is given (TrySavePurchase: their bag rows as
    // the take leaves them, SaveConsumed; memory at the commit, under the account lock), so a crash between the two
    // loses the rewards at worst. Before, the items were taken in memory only, left to the next session save, while
    // each reward was a new row at once: a crash in between kept the rewards and the items, which could be broken
    // again. The rewards are added under the bag lock after the commit; the transaction runs outside it, since a
    // session save takes the account lock and then the bag lock.
    private void HandleConfirm(GameSession session) {
        if (!session.DismantleOpened) {
            return;
        }

        var staged = new List<(long Uid, int Amount, List<(int Id, int Min, int Max)> Reward)>();
        lock (session.Item) {
            // The item can have changed since it was staged (locked, split, its pet summoned, a gem put in): drop
            // those slots.
            for (short slot = 0; slot < session.DismantleStaging.Length; slot++) {
                (long uid, int amount) = session.DismantleStaging[slot];
                if (uid == 0) {
                    continue;
                }
                Item? item = session.Item.Inventory.Get(uid);
                if (item == null || !DismantleRules.CanStage(amount, item.Amount, item.IsLockedOrUnlocking(), uid, session.Pet?.Pet.Uid ?? 0)
                        || !CanBreak(session, item)
                        || session.DismantleType == DONATION_TYPE && !CanDonate(session, item)) {
                    session.DismantleStaging[slot] = default;
                }
            }

            // Nothing staged, or nothing left of it: the client's result 5 says so and resets the dialog's
            // pending break.
            if (Array.TrueForAll(session.DismantleStaging, staged => staged == default)) {
                session.Send(ItemDismantlePacket.Error(5));
                return;
            }

            if (session.DismantleType == DONATION_TYPE) {
                Donate(session);
                return;
            }

            // Room for every reward at its max before anything is broken. The client's result 3 shows
            // s_err_inventory ("Your inventory is full.") and keeps the staged items.
            if (!CanHoldRewards(session, GetRewards(session))) {
                session.Send(ItemDismantlePacket.Error(3));
                return;
            }

            foreach ((long uid, int amount) in session.DismantleStaging) {
                Item? item = session.Item.Inventory.Get(uid);
                if (uid == 0 || item == null) {
                    continue;
                }
                // The reward is read before the take: a partial take lowers item.Amount, and GetReward gives
                // nothing once the stack holds less than the staged amount.
                staged.Add((uid, amount, GetReward(item, amount).ToList()));
            }
        }

        // All staged items are taken or none: a bag row that no longer holds its staged amount (changed on another
        // thread since the check) refuses the whole transaction. Refused, nothing is taken or given, the staged items
        // stay and result 4 (no notice; 5 would say nothing is staged) resets the dialog's pending break.
        var taken = new List<(long Uid, int Amount, List<(int Id, int Min, int Max)> Reward)>();
        if (!session.TrySavePurchase(db => {
                foreach ((long uid, int amount, _) in staged) {
                    if (!session.Item.Inventory.SaveConsumed(db, uid, amount)) {
                        return false;
                    }
                }
                db.AfterCommit(() => {
                    foreach ((long Uid, int Amount, List<(int Id, int Min, int Max)> Reward) entry in staged) {
                        if (session.Item.Inventory.ConsumeStored(entry.Uid, entry.Amount)) {
                            taken.Add(entry);
                        } else {
                            // The row is stored as broken, but the item left the bag between its save and the commit (the
                            // bag lock is not held across the transaction): where it went keeps its amount in memory, so
                            // that place's next save writes it back. Its reward is not given; logged so it is seen.
                            Logger.Error("Dismantle {ItemUid} x{Amount}: stored as broken but not taken from the bag of {CharacterId}",
                                entry.Uid, entry.Amount, session.CharacterId);
                        }
                    }
                });
                return true;
            })) {
            session.Send(ItemDismantlePacket.Error(4));
            return;
        }

        lock (session.Item) {
            Array.Clear(session.DismantleStaging);

            var rewards = new Dictionary<int, (int Min, int Max)>();
            foreach ((_, _, List<(int Id, int Min, int Max)> reward) in taken) {
                foreach ((int id, int min, int max) in reward) {
                    (int Min, int Max) prev = rewards.GetValueOrDefault(id, (0, 0));
                    rewards[id] = (prev.Min + min, prev.Max + max);
                }
            }

            var result = new Dictionary<int, int>();
            foreach ((int id, (int min, int max)) in rewards) {
                int total = DismantleRules.Roll(min, max, Random.Shared);
                result[id] = total;
                // An unknown reward id gives nothing (the loop used to spin on it forever).
                if (!ItemMetadata.TryGet(id, out ItemMetadata? rewardMetadata)) {
                    continue;
                }
                // One item per stack: the whole remainder was given on every pass, so a reward above
                // the stack size was paid more than once.
                foreach (int stack in DismantleRules.Stacks(total, rewardMetadata.Property.SlotMax)) {
                    Item? item = session.Field?.ItemDrop.CreateItem(id, amount: stack);
                    if (item == null) {
                        break;
                    }
                    // The room check counts each stack on its own, so a stack it misjudged goes by mail.
                    if (!session.Item.Inventory.Add(item, true)) {
                        session.Item.MailOrKeep(item);
                    }
                }
            }

            session.Send(ItemDismantlePacket.Result(session.DismantleType, result));
            // Each item broken counts for item_break (74000011 "Dismantle 1 item", 10002700 dismantles 10).
            // KMS2 order: the items taken, the rewards, the result, then the trophy updates.
            foreach ((_, int amount, _) in taken) {
                session.ConditionUpdate(ConditionType.item_break, counter: amount);
            }
        }
    }

    private void HandleAutoAdd(GameSession session, IByteReader packet) {
        if (!session.DismantleOpened) {
            return;
        }

        // CItemBreakManager::SendItemDismantleMode6(type, rank): the type is the "type" member of the
        // dialog's m_bundleTypeDropdown row, an inventory tab (UIItemBreakDialog::OnLoadComplete keys
        // its row map by it). The dialog offers only equip, skin, gem and pet; rank is 1..6, "or below".
        byte tab = packet.ReadByte();
        byte rarity = packet.ReadByte();
        if (!InventoryTab.TryFromClient(tab, out InventoryType type)
                || type is not (InventoryType.Gear or InventoryType.Outfit or InventoryType.Gemstone or InventoryType.Pets)) {
            return;
        }

        IList<Item> items = session.Item.Inventory.Filter(item => item.Rarity <= rarity, type);
        var added = new List<(short Slot, long Uid, int Amount)>();
        for (short slot = 0, i = 0; slot < session.DismantleStaging.Length && i < items.Count; slot++) {
            if (session.DismantleStaging[slot] != default) {
                continue;
            }

            while (i < items.Count) {
                Item item = items[i++];
                if (session.DismantleStaging.Any(existing => existing.Uid == item.Uid)) {
                    continue;
                }

                // The same rule as Stage, for every type (pets had none before).
                if (item.IsLocked || !CanBreak(session, item)) {
                    continue;
                }
                if (session.DismantleType == DONATION_TYPE && !CanDonate(session, item)) {
                    continue;
                }

                switch (type) {
                    case InventoryType.Gear or InventoryType.Gemstone:
                        if (!item.Metadata.Limit.EnableBreak || item.Transfer?.DisableBreak == true) {
                            continue;
                        }
                        break;
                    case InventoryType.Outfit:
                        if (item.GachaDismantleId == 0) {
                            continue;
                        }
                        break;
                }

                session.DismantleStaging[slot] = (item.Uid, item.Amount);
                added.Add((slot, item.Uid, item.Amount));
                break;
            }
        }

        // One list packet (client mode 6) for the whole auto-add, as the client's reader for this request expects.
        session.Send(ItemDismantlePacket.StageList(added));
        SendPreview(session);
    }

    // The donation box's confirm: the staged items are taken and nothing is given. UIItemBreakDonationDialog's
    // result handler (vfunc_84) reads no reward list, it only releases its bindings and ends the break, so the
    // result carries none. The donation counts for donation_item (trophy 22500042) and donation_type with the
    // item's type as code (the Green Hoods missions 93000071, 93000072 and 93000149, code "1,0,0"), not for
    // item_break. Called under the item lock with every staged slot checked.
    private static void Donate(GameSession session) {
        var donated = new List<(int Type, int Amount)>();
        for (short slot = 0; slot < session.DismantleStaging.Length; slot++) {
            (long uid, int amount) = session.DismantleStaging[slot];
            Item? item = session.Item.Inventory.Get(uid);
            if (item == null) {
                continue;
            }
            int type = item.Metadata.Property.Type;
            if (session.Item.Inventory.Consume(uid, amount)) {
                donated.Add((type, amount));
            }
        }

        Array.Clear(session.DismantleStaging);
        session.Send(ItemDismantlePacket.Result(DONATION_TYPE, new Dictionary<int, int>()));
        foreach ((int type, int amount) in donated) {
            session.ConditionUpdate(ConditionType.donation_item, counter: amount);
            session.ConditionUpdate(ConditionType.donation_type, counter: amount, codeLong: type);
        }
    }

    private bool CanHoldRewards(GameSession session, IDictionary<int, (int Min, int Max)> rewards) {
        List<(int Id, int Amount)> stacks = DismantleRules.MaxRewardStacks(rewards.AsReadOnly(),
            id => ItemMetadata.TryGet(id, out ItemMetadata? metadata) ? metadata.Property.SlotMax : null);
        var items = new List<Item>();
        foreach ((int id, int amount) in stacks) {
            Item? item = session.Field?.ItemDrop.CreateItem(id, amount: amount);
            if (item == null) {
                continue;
            }
            // Currency, medals and furnishings go elsewhere (InventoryManager.Add) and take no slot.
            if (item.IsCurrency() || item.Type.IsMedal || item.Type.IsFurnishing) {
                continue;
            }
            items.Add(item);
        }
        return items.Count == 0 || session.Item.Inventory.CanAdd(items);
    }

    private IDictionary<int, (int Min, int Max)> GetRewards(GameSession session) {
        var rewards = new Dictionary<int, (int Min, int Max)>();
        foreach ((long uid, int amount) in session.DismantleStaging) {
            Item? item = session.Item.Inventory.Get(uid);
            if (item == null || item.Amount < amount) {
                continue;
            }

            foreach ((int id, int min, int max) in GetReward(item, amount)) {
                (int Min, int Max) prev = rewards.GetValueOrDefault(id, (0, 0));
                rewards[id] = (prev.Min + min, prev.Max + max);
            }
        }

        return rewards;
    }

    private IEnumerable<(int Id, int Min, int Max)> GetReward(Item item, int amount) {
        if (amount <= 0 || item.Amount < amount) {
            yield break;
        }

        if (TableMetadata.ItemBreakTable.Entries.TryGetValue(item.Id, out IReadOnlyList<ItemBreakTable.Ingredient>? ingredients)) {
            foreach (ItemBreakTable.Ingredient ingredient in ingredients) {
                yield return (ingredient.ItemId, ingredient.Amount * amount, ingredient.Amount * amount);
            }
        } else if (item.GachaDismantleId != 0 && TableMetadata.GachaInfoTable.Entries.TryGetValue(item.GachaDismantleId, out GachaInfoTable.Entry? gachaEntry)) {
            yield return (gachaEntry.CoinItemId, gachaEntry.CoinItemAmount, gachaEntry.CoinItemAmount);
        } else if (item.Metadata.Property.IsSkin) {
            // An outfit without a break table entry gives what the script's calcMeratSkinItemBreakReward gives
            // (the client lists it the same way); one with none cannot be staged in the client.
            (_, int count, int? rewardId, int? rewardAmount, _) = Lua.CalcMeratSkinItemBreakReward(
                (ushort) item.Metadata.Limit.Level, item.Rarity, 0, item.Metadata.Property.SkinType);
            if (count > 0 && rewardId is > 0 && rewardAmount is > 0) {
                yield return (rewardId.Value, rewardAmount.Value * amount, rewardAmount.Value * amount);
            }

            // Each opened socket gives back calcMeratSkinItemBreakRefundPercent of its unlock ingredient (the
            // client's ItemBreakCommon adds it to the reward list); the confirm sums it with a reward of the same item.
            int openSockets = item.Socket?.UnlockSlots ?? 0;
            if (openSockets > 0) {
                (_, string unlockTag, int unlockCount) = Lua.CalcItemSocketUnlockIngredient(0, item.Rarity,
                    (ushort) item.Metadata.Limit.Level, 0, item.Metadata.Property.SkinType);
                int refund = DismantleRules.SkinSocketRefund(unlockCount, (int) Lua.CalcMeratSkinItemBreakRefundPercent(), openSockets);
                if (refund > 0 && TagItemIds.TryGetValue(unlockTag, out int refundId)) {
                    yield return (refundId, refund * amount, refund * amount);
                }
            }
        } else {
            // Gear: onyx by the sell price, and the chaos onyx row, which KMS2 lists at 0 too
            // (DismantleRules.Onyx). The enchant level's part is not known.
            long[] prices = item.Metadata.Property.SellPrices;
            long price = prices.Length > 2 ? prices[2] : 0;
            bool oneHanded = item.Metadata.SlotNames.Contains(EquipSlot.OH);
            int onyx = DismantleRules.Onyx(price, item.Rarity, oneHanded) * amount;
            (int chaosMin, int chaosMax) = DismantleRules.ChaosOnyx(item.Rarity, oneHanded);
            yield return (ONYX_ID, onyx, onyx);
            yield return (CHAOS_ONYX_ID, chaosMin * amount, chaosMax * amount);
        }
    }
}
