using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Tools.Extensions;
using Serilog;
using static Maple2.Model.Error.StorageInventoryError;

namespace Maple2.Server.Game.Manager.Items;

public sealed class StorageManager : IDisposable {
    private const int BATCH_SIZE = 10;

    private readonly GameSession session;

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    private ConstantsTable Constants => session.ServerTableMetadata.ConstantsTable;
    // ReSharper restore All
    #endregion

    private readonly ItemCollection items;
    private long mesos;
    private short expand;

    public StorageManager(GameSession session) {
        this.session = session;

        using GameStorage.Request db = session.GameStorage.Context();
        (mesos, expand) = db.GetStorageInfo(session.AccountId);

        items = new ItemCollection((short) (Constant.BaseStorageCount + expand));

        foreach (Item item in db.GetStorage(session.AccountId)) {
            if (items.Add(item).Count == 0) {
                Log.Error("Failed to add storage item:{Uid}", item.Uid);
            }
        }
    }

    // The mesos, the expansion and the items, written in db's open transaction: the session's save (with the bag,
    // after its generation check) or the close's own (SaveAlone). The mesos are written whole each time.
    public bool Save(GameStorage.Request db) {
        lock (session.Item) {
            return db.SaveStorageInfo(session.AccountId, mesos, expand) & db.SaveItems(session.AccountId, items.ToArray());
        }
    }

    // A close stores the storage, except after the save before a move stored it (GameSession.MoveStored): the next
    // server may have loaded the account already, and a write from here would land after that load. The close's
    // write is the session's (GameSession.SaveAlone): it writes nothing once another entry of the account claimed it
    // (a relog whose kick of this session did not wait for its end).
    // The write is made outside the bag lock (Save takes it): SaveAlone locks the account row first, as the
    // session's save does before it takes the bag lock.
    public void Dispose() {
        if (!session.MoveStored) {
            session.SaveAlone("Storage", Save);
        }
        session.Storage = null;
    }

    public bool HoldsItemId(int itemId) {
        lock (session.Item) {
            return items.Any(item => item.Id == itemId);
        }
    }

    // The client offers to destroy a stored item only when a character outside the account binds it
    // (StoreSlot::vfunc_26, storeslot.cpp:415-498): the item's own binding or a gem's (FUN_1406344b0), else the
    // character that stored a moveDisable item, not in the account's character list (a deleted character). Any other
    // item is taken out and dropped. Before, any stored item was destroyed on request, a locked one or one another
    // character of the account stored included. A pet whose bag holds items is kept: its bag's rows would be left.
    public void Delete(long uid) {
        lock (session.Item) {
            Item? item = items.Get(uid);
            if (item == null || InventoryManager.PetBagHasItems(item)) {
                return;
            }
            long bound = FittingDollRules.BoundOtherOwner(item, session.CharacterId);
            if (bound == 0 && item.Binding is { CharacterId: not 0 } storedBy && storedBy.CharacterId != session.CharacterId) {
                bound = storedBy.CharacterId;
            }
            if (bound == 0) {
                return;
            }
            using (GameStorage.Request db = session.GameStorage.Context()) {
                if (db.GetCharacterAccounts([bound]).TryGetValue(bound, out long accountId) && accountId == session.AccountId) {
                    return;
                }
            }

            if (items.Remove(uid, out item)) {
                session.Item.Inventory.Discard(item);
                session.Send(StorageInventoryPacket.Remove(uid));
            }
        }
    }

    public void Load() {
        lock (session.Item) {
            session.Send(StorageInventoryPacket.Reset());
            session.Send(StorageInventoryPacket.SlotsExpanded(expand));
            session.Send(StorageInventoryPacket.UpdateMesos(mesos));
            session.Send(StorageInventoryPacket.SlotsUsed(items.Count));
            foreach (ImmutableList<Item> batch in items.Batch(BATCH_SIZE)) {
                session.Send(StorageInventoryPacket.Load(batch));
            }
        }
    }

    public void Deposit(long uid, short slot, int amount) {
        lock (session.Item) {
            Item? deposit = session.Item.Inventory.Get(uid);
            if (deposit == null || !StorageRules.IsCount(amount, deposit.Amount) || SurvivalItemRules.IsMatchOnly(deposit.Metadata)) {
                session.Send(StorageInventoryPacket.Error(s_item_err_invalid_count));
                return;
            }
            // The client keeps the pet that is out in the inventory and never asks.
            if (!StorageRules.CanDeposit(uid, session.Pet?.Pet.Uid ?? 0)) {
                return;
            }
            // Nor the score that is being played.
            if (StorageRules.IsPlayedScore(uid, session.Instrument?.Score?.Uid ?? 0)) {
                return;
            }
            // A pet whose bag holds items: the bag's rows are the pet uid's, so another character of the account took
            // them out with it, bound and moveDisable items too. The client does not test the bag (store.cpp:600);
            // the trade, the shop and the black market refuse such a pet the same way.
            if (InventoryManager.PetBagHasItems(deposit)) {
                session.Send(StorageInventoryPacket.Error(s_item_err_binditem));
                return;
            }

            // A moveDisable item carries the character that stored it: the client shows the name and lets only
            // that character take it out. It stacks only with what the same character stored.
            ItemBinding? storedBy = deposit.Metadata.Property.MoveDisable
                ? new ItemBinding(session.CharacterId, session.Player.Value.Character.Name)
                : null;
            if (items.OpenSlots == 0) {
                ItemBinding? held = deposit.Binding;
                deposit.Binding = storedBy;
                int remaining = items.GetStackResult(deposit, amount);
                deposit.Binding = held;
                if (amount == remaining) {
                    session.Send(StorageInventoryPacket.Error(s_item_err_store_full));
                    return;
                }

                // Stack what we can and ignore the rest.
                amount -= remaining;
            }

            // A part split off a stack is the account's row from the split on (the split writes the stack lowered):
            // a stop before the storage's write below finds it in the storage, not lost at owner 0.
            if (!session.Item.Inventory.Remove(uid, out deposit, amount, splitOwner: session.AccountId)) {
                return;
            }

            ItemBinding? bagBinding = deposit.Binding;
            deposit.Slot = slot;
            deposit.Binding = storedBy;
            IList<(Item, int Added)> result = items.Add(deposit, true);
            if (!StoreDeposit(deposit, bagBinding, result)) {
                return;
            }
            // Never expected (the room was counted above): a rest the storage did not take, in no slot of it, goes
            // back to the bag (or the mail) with its row. Before, it stayed out of both, its row at the account.
            if (deposit.Amount > 0 && !result.Any(entry => ReferenceEquals(entry.Item1, deposit))) {
                Log.Error("Storage deposit {Uid} ({ItemId}) of {CharacterId}: {Amount} not taken by the storage, returned",
                    deposit.Uid, deposit.Id, session.CharacterId, deposit.Amount);
                deposit.Slot = -1;
                deposit.Binding = bagBinding;
                if (!session.Item.AddOrMail(deposit, commit: true, returned: true)) {
                    Log.Error("Storage deposit {Uid} ({ItemId} x{Amount}) of {CharacterId} not returned", deposit.Uid, deposit.Id,
                        deposit.Amount, session.CharacterId);
                }
            }

            foreach ((Item item, int _) in result) {
                session.Send(deposit.Uid == item.Uid
                    ? StorageInventoryPacket.Add(item)
                    : StorageInventoryPacket.Update(item.Uid, item.Amount));
            }
        }
    }

    // A deposit's rows are written at once, in one save: the stored stacks it went into and its own row, at the
    // account when it took a slot, at owner 0 when it was used up in the stacks. Before, a used-up deposit's row stayed
    // the character's and nothing wrote it again (the bag let go of it at the remove), so the next login loaded the
    // deposited items into the bag while the storage held them too; and the rest waited for the storage's close, so a
    // stop after a session save had stored the bag without them lost what was put in. A save that fails takes the
    // stacks back and returns the deposit to the bag; false then.
    private bool StoreDeposit(Item deposit, ItemBinding? bagBinding, IList<(Item Item, int Added)> result) {
        bool usedUp = deposit.Amount <= 0;
        using (GameStorage.Request db = session.GameStorage.Context()) {
            if (db.SaveItems(session.AccountId, result.Select(entry => entry.Item).ToArray(), usedUp ? [deposit] : [])) {
                return true;
            }
        }

        foreach ((Item stack, int added) in result.Where(entry => !ReferenceEquals(entry.Item, deposit))) {
            stack.Amount -= added;
            deposit.Amount += added;
        }
        if (!usedUp) {
            items.Remove(deposit.Uid, out _);
        }
        deposit.Slot = -1;
        deposit.Binding = bagBinding;
        Log.Error("Storage deposit {Uid} ({ItemId}) of {CharacterId} not written", deposit.Uid, deposit.Id, session.CharacterId);
        // The return's writes can fail too (the database refuses them all): the piece is then put back in memory
        // only (an add without commit writes nothing), so the next bag save writes its row with the stack it joined.
        // Left out, a split piece's row stayed the account's while the bag's next save wrote the stack's whole
        // amount, and a reload had the piece in storage and in the bag.
        if (!session.Item.AddOrMail(deposit, commit: true, returned: true) && !session.Item.Inventory.Add(deposit, commit: false, returned: true)) {
            Log.Error("Storage deposit {Uid} ({ItemId} x{Amount}) of {CharacterId} not returned", deposit.Uid, deposit.Id, deposit.Amount, session.CharacterId);
        }
        session.Send(StorageInventoryPacket.Error(s_store_err_code));
        return false;
    }

    public void Withdraw(long uid, short slot, int amount) {
        lock (session.Item) {
            Item? withdraw = items.Get(uid);
            if (withdraw == null || !StorageRules.IsCount(amount, withdraw.Amount)) {
                session.Send(StorageInventoryPacket.Error(s_item_err_invalid_count));
                return;
            }

            // An item bound to another character stays in, except a gemless skin while a TransferItemBound event runs
            // (StoreSlot::vfunc_26, storeslot.cpp:441, tests the same before it asks): it leaves with the binding of
            // the character that takes it.
            ItemBinding? bound = withdraw.Transfer?.Binding;
            bool transfer = false;
            if (bound != null && bound.CharacterId != session.CharacterId) {
                if (!EventSaleRules.TransfersBound(session.FindEvent(GameEventType.TransferItemBound), withdraw)) {
                    session.Send(StorageInventoryPacket.Error(s_item_err_binditem_store_out));
                    return;
                }
                transfer = true;
            }
            // A moveDisable item leaves with the character that stored it (the client tests the same before it
            // asks, store.cpp:633, with the same text).
            ItemBinding? storedBy = withdraw.Binding;
            if (!StorageRules.CanTakeOut(storedBy?.CharacterId ?? 0, session.CharacterId)) {
                session.Send(StorageInventoryPacket.Error(s_item_err_moveDisableitem_store_out));
                return;
            }

            // A failed add discards the item: with no room it must not leave the storage. In the bag it carries no storing
            // character, so it is matched with the bag's stacks without one.
            withdraw.Binding = null;
            bool fits = session.Item.Inventory.CanAdd(withdraw, amount, returned: true);
            withdraw.Binding = storedBy;
            if (!fits) {
                session.Send(ItemInventoryPacket.Error(Maple2.Model.Error.ItemInventoryError.s_err_inventory));
                return;
            }

            if (!RemoveInternal(uid, amount, out withdraw)) {
                return;
            }

            short storedSlot = withdraw.Slot;
            withdraw.Slot = slot;
            withdraw.Binding = null;
            ItemBinding? heldBinding = withdraw.Transfer?.Binding;
            if (transfer) {
                withdraw.Transfer?.Rebind(session.Player.Value.Character);
            }
            if (!session.Item.Inventory.Add(withdraw, commit: true, returned: true)) {
                // The bag did not take it (no field yet, or no such tab): it goes back into the storage.
                withdraw.Slot = storedSlot;
                withdraw.Binding = storedBy;
                if (transfer && heldBinding != null) {
                    withdraw.Transfer?.RestoreBinding(heldBinding);
                }
                IList<(Item Item, int Added)> result = items.Add(withdraw, true);
                // Written at once, in one save: a part split off a stack is the character's row by now, and the
                // storage's close alone would store the stack whole again beside it. Joined to a stack again, its row
                // is given up.
                bool usedUp = withdraw.Amount <= 0;
                using (GameStorage.Request db = session.GameStorage.Context()) {
                    if (!db.SaveItems(session.AccountId, result.Select(entry => entry.Item).ToArray(), usedUp ? [withdraw] : []) && usedUp) {
                        // Left to the bag's next save.
                        session.Item.Inventory.Discard(withdraw);
                    }
                }
                foreach ((Item item, int _) in result) {
                    session.Send(withdraw.Uid == item.Uid
                        ? StorageInventoryPacket.Add(item)
                        : StorageInventoryPacket.Update(item.Uid, item.Amount));
                }
            }
        }
    }

    public bool Move(long uid, short dstSlot) {
        lock (session.Item) {
            if (dstSlot < 0 || dstSlot >= items.Size) {
                return false;
            }

            if (items.Remove(uid, out Item? srcItem)) {
                short srcSlot = srcItem.Slot;
                if (items.RemoveSlot(dstSlot, out Item? removeDst)) {
                    items[srcSlot] = removeDst;
                }

                items[dstSlot] = srcItem;
                session.Send(StorageInventoryPacket.Move(removeDst?.Uid ?? 0, srcSlot, uid, dstSlot));
            }

            return true;
        }
    }

    // Deposit/Withdraw Mesos
    private bool CanDepositMeso(long amount) => 0 <= amount && amount <= StorageRules.MaxMesos - mesos;
    public void DepositMesos(long amount) {
        lock (session.Item) {
            if (!CanDepositMeso(amount)) {
                // More than the storage holds has its own text (s_store_err_deposit_max_money).
                session.Send(StorageInventoryPacket.Error(amount > 0
                    ? s_store_err_deposit_max_money
                    : s_store_err_deposit_invalid_money));
                return;
            }
            if (!StorageRules.IsRequestAmount(amount, Constants.StoreDepositMax)) {
                session.Send(StorageInventoryPacket.Error(s_store_err_deposit_invalid_money));
                return;
            }

            // Checked and taken in one step: a take on another thread between a check and the take made it throw.
            if (!session.Currency.TryTakeMeso(amount)) {
                session.Send(StorageInventoryPacket.Error(s_store_err_deposit_invalid_money));
                return;
            }

            mesos += amount;
            session.Send(StorageInventoryPacket.UpdateMesos(mesos));
        }
        // A deposit that is not stored goes back before the account lock does: no other store writes the wallet
        // without it.
        if (!session.TrySavePurchase(db => db.SaveStorageInfo(session.AccountId, mesos, expand), undo: () => {
                lock (session.Item) {
                    mesos -= amount;
                }
                session.Currency.ReturnMeso(amount);
            })) {
            MesoMoveRefused();
        }
    }

    private bool CanWithdrawMeso(long amount) => 0 <= amount && amount <= mesos;
    public void WithdrawMesos(long amount) {
        lock (session.Item) {
            if (!CanWithdrawMeso(amount) || !StorageRules.IsRequestAmount(amount, Constants.StoreWithdrawMax)) {
                session.Send(StorageInventoryPacket.Error(s_store_err_deposit_invalid_money));
                return;
            }

            if (session.Currency.CanAddMeso(amount) != amount) {
                session.Send(StorageInventoryPacket.Error(s_store_err_deposit_invalid_money));
                return;
            }

        }

        // The mesos reach the wallet inside the store that takes them out of the storage's row, and a refused store
        // takes them back before the account lock is given back: every other store writes both or neither.
        (long Meso, long Meret, long GameMeret) added = default;
        if (!session.TrySavePurchase(db => {
                if (!CanWithdrawMeso(amount)) {
                    return false;
                }
                added = session.Currency.AddUnsent(amount, 0, 0);
                if (added.Meso != amount || !db.SaveStorageInfo(session.AccountId, mesos - amount, expand)) {
                    return false;
                }
                db.AfterCommit(() => {
                    lock (session.Item) {
                        mesos -= amount;
                    }
                });
                return db.SaveCurrency(session.Player);
            }, undo: () => session.Currency.TakeBackAdded(added))) {
            MesoMoveRefused();
            return;
        }
        session.Send(StorageInventoryPacket.UpdateMesos(mesos));
        session.Currency.NotifyAdded(added);
    }

    // The storage's mesos are stored with the character's at each move, in one transaction (the storage used to be
    // stored only when it closed, so a crash after an autosave kept a withdrawal in both places or lost a deposit).
    // A move that is not stored is undone, so the session again holds what the database holds, and the client is told.
    private void MesoMoveRefused() {
        session.Send(StorageInventoryPacket.UpdateMesos(mesos));
        session.Send(StorageInventoryPacket.Error(s_store_err_code));
    }

    public void Expand() {
        lock (session.Item) {
            // StoreExpandMaxSlotCount counts the added slots: the client offers the expansion while its slot
            // count is below the constant plus the 36 slots a storage starts with.
            if (!StorageRules.CanExpand(expand, Constant.InventoryExpandRowCount, Constants.StoreExpandMaxSlotCount)) {
                session.Send(StorageInventoryPacket.Error(s_store_err_expand_max));
                return;
            }
        }

        long price = Constants.StoreExpandPrice1Row;
        if (!session.Currency.TryTakeMeret(price, notify: false)) {
            session.Send(StorageInventoryPacket.Error(s_cannot_charge_merat));
            return;
        }
        // The merets and the slots are stored together, outside the bag lock (the purchase save takes the account lock
        // first). Before, the slots waited for the next save of the storage: a store of the wallet meanwhile wrote the
        // merets alone, and a crash lost the slots.
        if (!session.TrySavePurchase(db => {
                if (!db.SaveStorageInfo(session.AccountId, mesos, (short) (expand + Constant.InventoryExpandRowCount))) {
                    return false;
                }
                db.AfterCommit(() => {
                    lock (session.Item) {
                        expand += Constant.InventoryExpandRowCount;
                        items.Expand((short) (items.Size + Constant.InventoryExpandRowCount));
                    }
                });
                return true;
            }, undo: () => session.Currency.ReturnMeret(price))) {
            session.Send(StorageInventoryPacket.Error(s_store_err_code));
            return;
        }
        session.Currency.NotifyMeretTaken(price);

        // The client's reader of the expansion (CStore::Dispatch 0xd) sets the store's capacity; the items and
        // the mesos stay as they are. Dispatch 7 then shows the added slots in the open window with the expand
        // effect, so it comes second: its slot rebuild reads the capacity 0xd set.
        session.Send(StorageInventoryPacket.SlotsExpanded(expand));
        session.Send(StorageInventoryPacket.ExpandEffect());
    }

    public void Sort() {
        lock (session.Item) {
            items.Sort();

            session.Send(StorageInventoryPacket.Reset());
            foreach (ImmutableList<Item> batch in items.Batch(BATCH_SIZE)) {
                session.Send(StorageInventoryPacket.Reload(batch));
            }
        }
    }

    // An item a save left out leaves the bag (ItemManager.TakeLeftOut).
    public bool TakeLeftOut(long uid) {
        lock (session.Item) {
            return RemoveInternal(uid, -1, out _);
        }
    }

    #region Internal (No Locks)
    private bool RemoveInternal(long uid, int amount, [NotNullWhen(true)] out Item? removed) {
        if (amount > 0) {
            Item? item = items.Get(uid);
            if (item == null || item.Amount < amount) {
                session.Send(StorageInventoryPacket.Error(s_item_err_invalid_count));
                removed = null;
                return false;
            }

            // Otherwise, we would just do a full remove.
            if (item.Amount > amount) {
                using GameStorage.Request db = session.GameStorage.Context();
                // The part is the character's row from the split on (the split writes the stack lowered): a stop before
                // the bag's save finds it in the bag, not lost at owner 0.
                removed = db.SplitItem(session.CharacterId, item, amount);
                if (removed == null) {
                    return false;
                }
                item.Amount -= amount;

                session.Send(StorageInventoryPacket.Update(uid, item.Amount));
                return true;
            }
        }

        // Full remove of item
        if (items.Remove(uid, out removed)) {
            session.Send(StorageInventoryPacket.Remove(uid));
            return true;
        }

        return false;
    }
    #endregion
}
