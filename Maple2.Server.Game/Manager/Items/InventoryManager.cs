using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools.Extensions;
using Serilog;
using static Maple2.Model.Error.ItemInventoryError;

namespace Maple2.Server.Game.Manager.Items;

public class InventoryManager {
    private const int BATCH_SIZE = 10;

    private readonly GameSession session;

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    private ConstantsTable Constants => session.ServerTableMetadata.ConstantsTable;
    // ReSharper restore All
    #endregion

    private readonly Dictionary<InventoryType, ItemCollection> tabs;
    private readonly List<Item> delete;

    // The items that took part in a merge the database does not have yet (the stack and what it took in, emptied or not),
    // each with the number of its last merge. SaveRows keeps them together; empty after each bag save.
    private readonly Dictionary<Item, long> joined = new(ReferenceEqualityComparer.Instance);
    private long joins;
    // The rows SaveRows wrote in a transaction that is still open, each with the number of its item's last merge then
    // (0: none waited).
    private readonly ConditionalWeakTable<GameStorage.Request, Dictionary<long, long>> requestRows = new();

    private readonly ILogger logger = Log.Logger.ForContext<InventoryManager>();

    // takenOff: worn items that come off at load (EquipManager.TakeOverlapping). They take a free slot after the bag's
    // own items, or go by mail; one that cannot be mailed keeps its row as it is and the next load tries again.
    public InventoryManager(GameStorage.Request db, GameSession session, IReadOnlyCollection<Item>? takenOff = null) {
        this.session = session;
        tabs = new Dictionary<InventoryType, ItemCollection>();
        foreach (InventoryType type in Enum.GetValues<InventoryType>()) {
            session.Player.Value.Unlock.Expand.TryGetValue(type, out short expand);
            tabs[type] = new ItemCollection((short) (BaseSize(type) + expand));
        }

        delete = [];
        var overflow = new List<Item>();
        foreach ((InventoryType type, List<Item> load) in db.GetInventory(session.CharacterId)) {
            if (!tabs.TryGetValue(type, out ItemCollection? items)) continue;
            foreach (Item item in load) {
                if (items.Add(item).Count != 0) continue;
                overflow.Add(item);
            }
        }
        foreach (Item item in takenOff ?? []) {
            (ItemGroup group, short slot) = (item.Group, item.Slot);
            item.Group = ItemGroup.Default;
            item.Slot = -1;
            if (tabs[item.Inventory].Add(item).Count != 0) {
                logger.Information("Worn item {ItemUid} ({ItemId}) shared a slot with another one: put in the bag", item.Uid, item.Id);
                continue;
            }
            (item.Group, item.Slot) = (group, slot);
            overflow.Add(item);
        }
        MailOverflow(overflow);
    }

    // The pet's bag holds items (ItemPet.HasItems, read from the bag rows at load by GameStorage and written when the
    // pet is put away by PetManager): it cannot be destroyed, dismantled, sold or fed to another pet, since the bag's
    // rows would be left with no pet.
    public static bool PetBagHasItems(Item item) => item.Pet?.HasItems == true;

    // An item row the tab has no slot for at load: the tab is taken from the item data (Item.Inventory), so an ingest
    // that puts an item in another tab (PlayedClientItems.ClientType) can bring more items to a tab than it has slots,
    // and the client shows no item past the tab's size. Such a row went to owner 0 at the next save, which lost the
    // item. It now moves to a system mail of its own, as a reward that finds the bag full (ItemManager.MailItem); the
    // login's mail count (MailManager.Notify) shows it. When the mail is not made the row stays with the character,
    // out of the bag, and the next load tries again.
    // The player did nothing to get this mail and its item was theirs before: it does not run out with the usual
    // MailExpiryDays, which would delete the item (MailManager.DropExpired). The client hides a mail without an end and
    // shows the days left of one with (GetDaysLeftString), so the end is a far one.
    internal const int OverflowMailDays = 3650;

    private void MailOverflow(List<Item> overflow) {
        if (overflow.Count == 0) {
            return;
        }
        long expiry = DateTimeOffset.UtcNow.AddDays(OverflowMailDays).ToUnixTimeSeconds();
        // Another request: the rows loaded above are tracked by the caller's context.
        using GameStorage.Request db = session.GameStorage.Context();
        foreach (Item item in overflow) {
            (ItemGroup group, short slot) = (item.Group, item.Slot);
            item.Group = ItemGroup.Default;
            item.Slot = -1;
            var mail = new Mail {
                Type = MailType.System,
                ReceiverId = session.CharacterId,
                Content = "50000000", // id from string/en/systemmailcontentna.xml
                ExpiryTime = expiry,
            };
            mail.Items.Add(item);
            if (db.CreateMail(mail) is { } created) {
                logger.Warning("Item {ItemUid} ({ItemId}) found no slot in inventory {InventoryType}: mailed ({MailId})",
                    item.Uid, item.Id, item.Inventory, created.Id);
            } else {
                (item.Group, item.Slot) = (group, slot);
                logger.Error("Item {ItemUid} ({ItemId}) found no slot in inventory {InventoryType} and could not be mailed",
                    item.Uid, item.Id, item.Inventory);
            }
        }
    }

    private short BaseSize(InventoryType type) {
        return type switch {
            InventoryType.Gear => Constants.bagSlotTabGameCount[0],
            InventoryType.Outfit => Constants.bagSlotTabSkinCount[0],
            InventoryType.Mount => Constants.bagSlotTabSummonCount[0],
            InventoryType.Catalyst => Constants.bagSlotTabMaterialCount[0],
            InventoryType.FishingMusic => Constants.bagSlotTabLifeCount[0],
            InventoryType.Quest => Constants.bagSlotTabQuestCount[0],
            InventoryType.Gemstone => Constants.bagSlotTabGemCount[0],
            InventoryType.Misc => Constants.bagSlotTabMiscCount[0],
            InventoryType.LifeSkill => Constants.bagSlotTabMasteryCount[0],
            InventoryType.Pets => Constants.bagSlotTabPetCount[0],
            InventoryType.Consumable => Constants.bagSlotTabActiveSkillCount[0],
            InventoryType.Currency => Constants.bagSlotTabCoinCount[0],
            InventoryType.Badge => Constants.bagSlotTabBadgeCount[0],
            InventoryType.Lapenshard => Constants.bagSlotTabLapenShardCount[0],
            InventoryType.Fragment => Constants.bagSlotTabPieceCount[0],
            _ => throw new ArgumentOutOfRangeException($"Invalid InventoryType: {type}"),
        };
    }

    private short MaxExpandSize(InventoryType type) {
        return type switch {
            InventoryType.Gear => Constants.bagSlotTabGameCount[1],
            InventoryType.Outfit => Constants.bagSlotTabSkinCount[1],
            InventoryType.Mount => Constants.bagSlotTabSummonCount[1],
            InventoryType.Catalyst => Constants.bagSlotTabMaterialCount[1],
            InventoryType.FishingMusic => Constants.bagSlotTabLifeCount[1],
            InventoryType.Quest => Constants.bagSlotTabQuestCount[1],
            InventoryType.Gemstone => Constants.bagSlotTabGemCount[1],
            InventoryType.Misc => Constants.bagSlotTabMiscCount[1],
            InventoryType.LifeSkill => Constants.bagSlotTabMasteryCount[1],
            InventoryType.Pets => Constants.bagSlotTabPetCount[1],
            InventoryType.Consumable => Constants.bagSlotTabActiveSkillCount[1],
            InventoryType.Currency => Constants.bagSlotTabCoinCount[1],
            InventoryType.Badge => Constants.bagSlotTabBadgeCount[1],
            InventoryType.Lapenshard => Constants.bagSlotTabLapenShardCount[1],
            InventoryType.Fragment => Constants.bagSlotTabPieceCount[1],
            _ => throw new ArgumentOutOfRangeException($"Invalid InventoryType: {type}"),
        };
    }

    public void Load() {
        lock (session.Item) {
            foreach ((InventoryType type, ItemCollection items) in tabs) {
                session.Send(ItemInventoryPacket.Reset(type));
                session.Send(ItemInventoryPacket.ExpandCount(type, items.Size - BaseSize(type)));
                // Load items for above tab
                foreach (ImmutableList<Item> batch in items.Batch(BATCH_SIZE)) {
                    session.Send(ItemInventoryPacket.Load(batch));
                }
            }
        }
    }

    public bool Move(long uid, short dstSlot) {
        session.StateChanged();
        lock (session.Item) {
            if (dstSlot < 0) {
                session.Send(ItemInventoryPacket.Error(s_item_err_Invalid_slot));
                return false;
            }

            ItemCollection? items = tabs.Values.FirstOrDefault(collection => collection.Contains(uid));
            if (items == null || dstSlot >= items.Size) {
                return false;
            }

            // Attempt to stack
            Item? srcItem = items.Get(uid);
            if (srcItem != null) {
                IList<(Item, int)> results = items.Stack(srcItem, dstSlot);
                if (results.Count > 0) {
                    (Item item, int _) = results.First();
                    Joined([srcItem, item]);
                    if (srcItem.Amount == 0) {
                        items.Remove(uid, out _);
                        Discard(srcItem);

                        session.Send(ItemInventoryPacket.Remove(uid));
                    } else {
                        session.Send(ItemInventoryPacket.UpdateAmount(srcItem.Uid, srcItem.Amount));
                    }
                    session.Send(ItemInventoryPacket.UpdateAmount(item.Uid, item.Amount));

                    return true;
                }
            }

            if (items.Remove(uid, out srcItem)) {
                short srcSlot = srcItem.Slot;
                if (items.RemoveSlot(dstSlot, out Item? removeDst)) {
                    items[srcSlot] = removeDst;
                }

                items[dstSlot] = srcItem;

                session.Send(ItemInventoryPacket.Move(removeDst?.Uid ?? 0, srcSlot, uid, dstSlot));
            }

            return true;
        }
    }

    // onAdded: called with each inventory item that took part of the amount (a new row or a stack it merged into).
    // returned: the player's own item comes back as it left (a trade that did not complete, the bank, the pet's bag, an
    // equip slot, a listing taken back), so a bind-on-loot item is not bound by it. The client changes nothing on an
    // item for an offer. Before, every add bound it: the player could not trade it again, and a part split off a stack
    // no longer joined the stack it came from.
    public bool Add(Item add, bool notifyNew = false, bool commit = false, Action<Item>? onAdded = null, bool returned = false) {
        lock (session.Item) {
            // A returned item the full bag sent by mail carries a mark, used up by the add that takes it.
            if (add.Transfer is not { Returned: true } transfer) {
                return AddItem(add, notifyNew, commit, onAdded, returned);
            }
            transfer.Returned = false;
            if (AddItem(add, notifyNew, commit, onAdded, returned: true)) {
                return true;
            }
            transfer.Returned = true;
            return false;
        }
    }

    private bool AddItem(Item add, bool notifyNew, bool commit, Action<Item>? onAdded, bool returned) {
        session.StateChanged();
        lock (session.Item) {
            if (session.Field is null) {
                logger.Warning("Tried to add item while not in a field");
                return false;
            }

            // A currency or medal item that has a row (a mail attachment) is used up here; with commit its row is
            // written to owner 0 first and given only once that write is kept, so a failed write leaves it on the
            // mail and gives nothing. On the delete list only, the row stayed the mail's until the next character
            // save, and collecting the mail again gave it again.
            if (add.IsCurrency()) {
                if (!UseUp(add, commit)) {
                    return false;
                }
                AddCurrency(add);
                return true;
            }

            if (add.Type.IsMedal) {
                if (!UseUp(add, commit)) {
                    return false;
                }
                session.Survival.AddMedal(add);
                return true;
            }

            // Furnishing goes into furnishing storage, the whole amount or (storage full) nothing.
            if (add.Type.IsFurnishing) {
                if (!session.Item.Furnishing.TakeMailed(add, notifyNew)) {
                    return false;
                }
                session.Item.Inventory.Discard(add, commit);
                return true;
            }

            if (!tabs.TryGetValue(add.Inventory, out ItemCollection? items)) {
                session.Send(ItemInventoryPacket.Error(s_item_err_not_active_tab));
                return false;
            }

            // Bound before the split, so the pieces and the stacks they are matched with carry the same transfer.
            if (BindsOnAdd(add, returned)) {
                add.Transfer?.Bind(session.Player.Value.Character);
            }

            // More than one slot's worth goes in as pieces of at most SlotMax, all of it or none: the room is
            // checked up front with the stacking rule ItemCollection.Add uses (same id, rarity, transfer, lock,
            // binding and expiry), so a stack of the same id that does not take the item no longer counts as room.
            // Each piece fills the stacks that take it before it opens a slot, which needs no more slots than
            // the check counted. Delivering part and returning false made the callers drop, mail or refund the
            // full amount again (a duplicate) or nothing (a loss).
            int slotMax = Math.Max(1, add.Metadata.Property.SlotMax);
            if (add.Amount > slotMax) {
                if (items.OpenSlots < StorageRules.SlotsNeeded(items.GetStackResult(add), slotMax)) {
                    session.Send(ItemInventoryPacket.Error(s_err_inventory));
                    return false;
                }

                // An item that has a row (a mail attachment, a storage or market row) is split off its row: each
                // piece but the last is written as a new bag row in the same save that lowers the item's row, and
                // the last piece is the item itself, so its row moves to the bag. New pieces only, with the row
                // left as it was, gave the whole amount again on every relog (the mail still owned all of it).
                int total = add.Amount;
                int remaining = add.Amount;
                while (remaining > 0) {
                    Item piece;
                    if (add.Uid != 0 && remaining <= slotMax) {
                        // Stacked like the pieces before it (the room check and TakesAll count it so), not put in
                        // the slot it had where it came from (a mail attachment's slot is its place in the mail).
                        piece = add;
                        piece.Slot = -1;
                    } else if (add.Uid != 0) {
                        using (GameStorage.Request split = session.GameStorage.Context()) {
                            Item? splitOff = split.SplitItem(session.CharacterId, add, slotMax);
                            if (splitOff == null) {
                                logger.Error("Item {ItemId} x{Amount}: {Remaining} not split off after the room check",
                                    add.Id, total, remaining);
                                return false;
                            }
                            piece = splitOff;
                        }
                        add.Amount -= piece.Amount;
                    } else {
                        piece = add.Clone(newRow: true);
                        piece.Slot = -1;
                        piece.Amount = Math.Min(slotMax, remaining);
                    }
                    int chunk = piece.Amount; // An add that merges away completely leaves the piece at 0.
                    if (!Add(piece, notifyNew, commit, onAdded, returned)) {
                        // Only a database write fails here after the check. The pieces already given stay given;
                        // the item keeps the rest (its row too: a split lowered it), so a caller that drops or
                        // mails it on false hands out only that.
                        logger.Error("Item {ItemId} x{Amount}: {Remaining} not added after the room check",
                            add.Id, total, remaining);
                        if (add.Uid == 0) {
                            add.Amount = remaining;
                        }
                        return false;
                    }
                    remaining -= chunk;
                }

                return true;
            }

            // A new item gets its row only when it fits: a row created first stayed with the character at slot -1
            // when the bag was full, and the caller then mailed the item as another new row (a reward on a full
            // bag existed twice in the database).
            if (add.Uid == 0 && !items.Fits(add, stack: true)) {
                session.Send(ItemInventoryPacket.Error(s_err_inventory));
                return false;
            }

            using GameStorage.Request db = session.GameStorage.Context();

            bool justCreated = false;

            // If we are adding an item without a Uid, it needs to be created in db.
            if (add.Uid == 0) {
                // Slot MUST be -1 so we don't add directly to a slot.
                add.Slot = -1;

                Item? newAdd = db.CreateItem(session.CharacterId, add);
                if (newAdd == null) {
                    logger.Error("Failed to create item in database");
                    return false;
                }

                add = newAdd;
                justCreated = true;
            }

            int amountBefore = add.Amount;
            short slotBefore = add.Slot;
            IList<(Item, int Added)> result = items.Add(add, stack: true);
            if (result.Count == 0) {
                // A failed add leaves an item that already had a row as it was (ItemCollection.Add changes nothing
                // when it fails): its row stays with its owner, a mail or a storage, and the caller keeps it.
                // Discarding it here moved the row to owner 0, so an attachment collected into a full bag was lost.
                if (justCreated) {
                    Discard(add, commit);
                }
                session.Send(ItemInventoryPacket.Error(s_err_inventory));
                return false;
            }
            // An item that comes back to the bag with a uid on the delete list (taken, then given back as a copy with
            // its uid) is no longer deleted: the entry stayed, and once the item left the bag again (stored, traded,
            // mailed) the next save of the bag wrote its row to owner 0. A commit add takes the entry off only once its
            // save is kept (below): one that fails undoes the add, and the entry must still write the row.
            if (!commit) {
                Forget(add.Uid);
                if (result.Any(entry => !ReferenceEquals(entry.Item1, add))) {
                    Joined(result.Select(entry => entry.Item1).Append(add));
                }
            }

            bool mergedAway = add.Amount == 0;
            if (mergedAway && !commit) {
                Discard(add);
            }

            if (commit) {
                // The stacks the item merged into changed too. An item merged away completely is discarded in the
                // same save. A just-created item was written with its full amount; when part of it merged into
                // stacks, save its lowered amount as well, or the merged part exists twice in the database until
                // the next character save.
                List<Item> changed = result.Select(entry => entry.Item1).Where(item => item.Uid != add.Uid).ToList();
                if (add.Amount > 0 && (!justCreated || changed.Count > 0)) {
                    changed.Add(add);
                }
                // A failed save changes nothing in memory either: the item goes back to its row's owner (a mail
                // attachment stays in the mail, its row is still the mail's) and the caller gets false. The bag
                // keeping it while the row stayed the mail's gave the item twice after a crash before the next
                // character save. A just-created row is given back to owner 0, because the caller mails or drops
                // the item again as a new row.
                if ((changed.Count > 0 || mergedAway) && !SaveRows(db, changed.ToArray(), mergedAway ? [add] : [])) {
                    foreach ((Item item, int added) in result) {
                        if (item.Uid == add.Uid) {
                            items.Remove(add.Uid, out _);
                        } else {
                            item.Amount -= added;
                        }
                    }
                    add.Amount = amountBefore;
                    add.Slot = slotBefore;
                    if (justCreated) {
                        DeleteNow(add);
                    }
                    logger.Error("Item {ItemId} x{Amount}: the bag add was not saved", add.Id, amountBefore);
                    session.Send(ItemInventoryPacket.Error(s_err_inventory));
                    return false;
                }
                Forget(add.Uid);
                if (mergedAway) {
                    CountDestroyed(add);
                }
            }

            foreach ((Item item, int added) in result) {
                session.Send(item.Uid == add.Uid
                    ? ItemInventoryPacket.Add(add)
                    : ItemInventoryPacket.UpdateAmount(item.Uid, item.Amount));
                onAdded?.Invoke(item);

                if (notifyNew) {
                    session.Send(ItemInventoryPacket.NotifyNew(item.Uid, added));
                }
                session.ConditionUpdate(ConditionType.item_collect, codeLong: item.Id);
                // item_add counts what this add brought, not the stack it joined (KR 70600053: two of 20301082).
                session.ConditionUpdate(ConditionType.item_add, counter: added, codeLong: item.Id);
                session.Field?.Survival?.ItemGot(session.CharacterId, item.Id, added);
                session.Achievement.Update(ConditionType.item_exist, count: item.Amount, targetLong: session.Field?.MapId ?? 0, codeLong: item.Id);
                session.Quest.UpdateHeld(item.Id);
            }

            return true;
        }
    }

    // Stores adds made without commit in one save: the items that hold them (rows of their own and stacks they joined) and,
    // to owner 0, the rows that joined a stack whole. Both are written or neither: then the rows stay on the delete list,
    // and the next session save writes all of it. An item no longer in the bag is stored by where it went, a row no longer
    // on the list by the session save that took it off.
    public bool SaveAdded(IEnumerable<Item> holders, IEnumerable<Item> merged) {
        lock (session.Item) {
            Item[] held = holders.Where(item => ReferenceEquals(Get(item.Uid), item)).ToArray();
            Item[] emptied = merged.Where(delete.Contains).ToArray();
            if (held.Length == 0 && emptied.Length == 0) {
                return true;
            }
            using GameStorage.Request db = session.GameStorage.Context();
            if (!SaveRows(db, held, emptied)) {
                logger.Error("Items {Uids}: the bag adds were not saved; the next session save writes them", string.Join(",", held.Concat(emptied).Select(item => item.Uid)));
                return false;
            }
            foreach (Item item in emptied) {
                Forget(item.Uid);
            }
            return true;
        }
    }

    // A currency drop picked up. A meso's balance goes with the pickup code (CurrencyPacket.MesoPickup). The amount is
    // added first, so an exception (a packet, a quest's count) comes after it: the drop is picked up all the same, as one
    // put back on the field would be paid twice.
    public void AddPickedCurrency(Item currency) {
        lock (session.Item) {
            try {
                if (currency.IsMeso()) {
                    Discard(currency);
                    session.Currency.ChangeMeso(currency.Amount, CurrencyPacket.MesoPickup);
                } else {
                    Add(currency);
                }
            } catch (Exception ex) {
                logger.Error(ex, "Currency {ItemId} x{Amount} picked up, its update failed", currency.Id, currency.Amount);
            }
        }
    }

    // Adds an item picked up from the field: false when the item still holds an amount the bag or furnishing storage did
    // not take. An exception after pieces went in counts them as given, so the pickup gives none of them twice; one before
    // goes on to the caller, with nothing given. An item with a row (one a player dropped) is the character's row at once: on
    // the ground it is nobody's. Loot has no row before; its new one is written by the add itself.
    public bool AddPicked(Item item) {
        lock (session.Item) {
            int id = item.Id, amount = item.Amount;
            long before = Held();
            try {
                return Add(item, true, commit: item.Uid != 0);
            } catch (Exception ex) when (Held() > before) {
                int left = (int) Math.Max(0, amount - (Held() - before));
                logger.Error(ex, "Item {ItemId} x{Amount} picked up, its update failed; {Left} not added", id, amount, left);
                if (left > 0) {
                    item.Amount = left;
                }
                return left == 0;
            }

            long Held() => tabs.TryGetValue(item.Inventory, out ItemCollection? items) && !item.Type.IsFurnishing
                ? items.Where(held => held.Id == id).Sum(held => (long) held.Amount)
                : session.Item.Furnishing.StoredAmount(id);
        }
    }

    // The token wallet a currency item adds to; null for the others (mesos, merets, orbs, guild funds).
    public static CurrencyType? TokenOf(int itemId) => itemId switch {
        90000006 => CurrencyType.ValorToken,
        90000013 => CurrencyType.Rue,
        90000014 => CurrencyType.HaviFruit,
        90000017 => CurrencyType.Treva,
        90000022 => CurrencyType.ReverseCoin,
        90000023 => CurrencyType.MentorToken,
        90000024 => CurrencyType.MenteeToken,
        90000025 => CurrencyType.StarPoint,
        90000027 => CurrencyType.MesoToken,
        _ => null,
    };

    // Merets, event merets and red merets all add to the merets.
    // 90000011: // Meret (Secondary) and 90000015: // GameMeret (Secondary) add nothing.
    public static bool IsMeret(int itemId) => itemId is 90000004 or 90000016 or 90000020;

    private void AddCurrency(Item add) {
        if (TokenOf(add.Id) is { } token) {
            session.Currency.Change(token, add.Amount);
            return;
        }
        if (IsMeret(add.Id)) {
            session.Currency.ChangeMeret(add.Amount);
            return;
        }
        switch (add.Id) {
            case 90000001 or 90000002 or 90000003:
                session.Currency.ChangeMeso(add.Amount);
                break;
            case 90000008: // ExperienceOrb
                // No orb reaches here from a design lab's own room (its drops and pickups are closed), so it pays there too.
                session.Exp.AddExp(ExpType.expDrop, additionalExp: add.Amount, paysInLab: true);
                break;
            case 90000009: // SpiritOrb
                session.Stats.Values[BasicAttribute.Spirit].Add(add.Amount);
                session.Send(StatsPacket.Update(session.Player, BasicAttribute.Spirit));
                break;
            case 90000010: // StaminaOrb
                session.Stats.Values[BasicAttribute.Stamina].Add(add.Amount);
                session.Send(StatsPacket.Update(session.Player, BasicAttribute.Stamina));
                break;
            // case 90000005: // DungeonKey
            // case 90000007: // Karma
            // case 90000012: // Unknown (BookIcon)
            // case 90000018: // ShadowFragment
            // case 90000019: // DistinctPaul
            case 90000021: // GuildFunds: the guild's fund, added by the World (none without a guild)
                session.Guild.AddExpFund(0, add.Amount);
                break;
                // case 90000026: // Unknown (Blank)
        }
    }

    private static bool BindsOnAdd(Item item, bool returned) {
        return !returned && item.Transfer is { Returned: false } && item.Metadata.Limit.TransferType is TransferType.BindOnLoot;
    }

    // The item as Add puts it in the bag. A bind-on-loot item is bound before it is matched with the stacks, so the room
    // checks below match the bound item too. Matched unbound, it counted the room of an unbound stack it does not join (a
    // full bag passed the check of a trade or a mail) and not the room of the bound stack it does join.
    private Item AsAdded(Item item, bool returned) {
        if (!BindsOnAdd(item, returned)) {
            return item;
        }
        Item added = item.Clone();
        added.Slot = item.Slot;
        added.Transfer?.Bind(session.Player.Value.Character);
        return added;
    }

    // returned, here and in the checks below: as in Add.
    // A furnishing item goes into furnishing storage (Add), so the room asked about is there.
    public bool CanAdd(Item item, bool returned = false) {
        if (item.Type.IsFurnishing) {
            return session.Item.Furnishing.Takes([item]);
        }
        lock (session.Item) {
            if (tabs.TryGetValue(item.Inventory, out ItemCollection? items)) {
                return items.OpenSlots > 0 || items.GetStackResult(AsAdded(item, returned)) == 0;
            }

            return false;
        }
    }

    // Room for <paramref name="amount"/> pieces of the item: a free slot, or stacks that take all of them.
    public bool CanAdd(Item item, int amount, bool returned = false) {
        if (item.Type.IsFurnishing) {
            return session.Item.Furnishing.Takes(item, amount);
        }
        lock (session.Item) {
            return tabs.TryGetValue(item.Inventory, out ItemCollection? items)
                   && StorageRules.HasRoom(items.OpenSlots, items.GetStackResult(AsAdded(item, returned), amount));
        }
    }

    // Room for the whole amount of the item: what the stacks do not take fits the open slots at SlotMax each,
    // so Add takes all of it or (before it changes anything) none. Currency and medals need no slot; a furnishing
    // item needs room in furnishing storage for all of it (FurnishingManager.Takes).
    public bool HasRoomFor(Item item) {
        if (item.IsCurrency() || item.Type.IsMedal) {
            return true;
        }
        if (item.Type.IsFurnishing) {
            return session.Item.Furnishing.Takes([item]);
        }
        lock (session.Item) {
            return tabs.TryGetValue(item.Inventory, out ItemCollection? items)
                   && items.OpenSlots >= StorageRules.SlotsNeeded(items.GetStackResult(AsAdded(item, returned: false)), item.Metadata.Property.SlotMax);
        }
    }

    // Whether Add of each of the items in turn takes all of them. Currency and medals need no slot; the
    // furnishing items need room in furnishing storage for all of them together. taken: amounts used up before the adds
    // (uid, amount), whose room counts.
    public bool TakesAll(IEnumerable<Item> adds, IReadOnlyDictionary<long, int>? taken = null, bool returned = false) {
        lock (session.Item) {
            Item[] furnishings = adds.Where(item => !item.IsCurrency() && !item.Type.IsMedal && item.Type.IsFurnishing).ToArray();
            if (furnishings.Length > 0 && !session.Item.Furnishing.Takes(furnishings)) {
                return false;
            }
            foreach (IGrouping<InventoryType, Item> group in adds
                         .Where(item => !item.IsCurrency() && !item.Type.IsMedal && !item.Type.IsFurnishing)
                         .GroupBy(item => item.Inventory)) {
                if (!tabs.TryGetValue(group.Key, out ItemCollection? items) || !items.TakesAll(group.Select(item => AsAdded(item, returned)), taken)) {
                    return false;
                }
            }
            return true;
        }
    }

    public bool CanAdd(ICollection<Item> items) {
        lock (session.Item) {
            Item[] furnishings = items.Where(item => item.Type.IsFurnishing).ToArray();
            if (furnishings.Length > 0 && !session.Item.Furnishing.Takes(furnishings)) {
                return false;
            }
            // Group items by inventory type
            Dictionary<InventoryType, List<Item>> itemsByType = items.Where(item => !item.Type.IsFurnishing).GroupBy(item => item.Inventory)
                .ToDictionary(g => g.Key, g => g.ToList());

            foreach ((InventoryType inventoryType, List<Item> typeItems) in itemsByType) {
                if (!tabs.TryGetValue(inventoryType, out ItemCollection? collection)) {
                    return false;
                }

                short availableSlots = collection.OpenSlots;

                foreach (Item item in typeItems) {
                    int stackResult = collection.GetStackResult(AsAdded(item, returned: false));

                    if (stackResult == 0) {
                        // Item can be fully stacked, no slots needed
                        continue;
                    }

                    // Need a new slot
                    if (availableSlots <= 0) {
                        return false;
                    }
                    availableSlots--;
                }
            }

            return true;
        }
    }

    // notify false: a full remove without its ItemInventory packet; the caller sends it. |splitOwner| owns the row of a
    // part split off a stack: 0 (the default) for a part that is sold or dropped, the character for one that is still
    // theirs until a later write moves it (the trade window), so a crash before that write loads it again.
    public bool Remove(long uid, [NotNullWhen(true)] out Item? removed, int amount = -1, bool notify = true, long splitOwner = 0) {
        lock (session.Item) {
            return RemoveInternal(uid, amount, out removed, notify, splitOwner);
        }
    }

    // Takes amount of a stack out of the bag as an item of its own that comes back changed (an upgrade's gem or
    // lapenshard, the price taken in memory with it). Off a larger stack, the stack is lowered in memory only and the
    // piece's new row is made at owner 0: the next bag save writes the lowered stack, the piece where it went and the
    // price together, and a crash before it keeps the stack whole and the price. A split (Remove) wrote the stack at
    // once with what memory held, the price taken off it too, while the piece was lost. A whole stack leaves as
    // Remove takes it (its row and uid go with it).
    public bool TakeOff(long uid, int amount, [NotNullWhen(true)] out Item? piece) {
        lock (session.Item) {
            Item? item = tabs.Values.FirstOrDefault(collection => collection.Contains(uid))?.Get(uid);
            if (item == null || amount <= 0 || item.Amount < amount) {
                session.Send(ItemInventoryPacket.Error(s_item_err_invalid_count));
                piece = null;
                return false;
            }
            if (item.Amount == amount) {
                return RemoveInternal(uid, amount, out piece);
            }

            Item part = item.Clone(newRow: true);
            part.Amount = amount;
            part.Slot = -1;
            using (GameStorage.Request db = session.GameStorage.Context()) {
                piece = db.CreateItem(0, part);
            }
            if (piece == null) {
                return false;
            }
            item.Amount -= amount;
            session.Send(ItemInventoryPacket.UpdateAmount(uid, item.Amount));
            session.Quest.UpdateHeld(item.Id);
            return true;
        }
    }

    public bool Consume(long uid, int amount = -1) {
        lock (session.Item) {
            return ConsumeInternal(uid, amount);
        }
    }

    public bool Consume(ICollection<IngredientInfo> ingredients) {
        lock (session.Item) {
            return Apply(PlanConsume(ingredients));
        }
    }

    // The stacks Consume(ingredients) takes and how many of each, or null when the bag does not hold them all.
    // Entries naming the same tag add up (each stack is counted once, not once per entry). beside: what the same use
    // takes besides (a crystal, a lock item), which does not count for the ingredients.
    public IReadOnlyList<(long Uid, int Amount)>? PlanConsume(ICollection<IngredientInfo> ingredients,
            IReadOnlyList<(long Uid, int Amount)>? beside = null) {
        lock (session.Item) {
            Dictionary<ItemTag, int> needed = new();
            foreach (IngredientInfo info in ingredients) {
                if (info.Amount <= 0) {
                    continue;
                }
                needed[info.Tag] = needed.GetValueOrDefault(info.Tag) + info.Amount;
            }

            var plan = new List<(long Uid, int Amount)>();
            foreach ((ItemTag tag, int amount) in needed) {
                int remaining = amount;
                foreach (Item ingredient in Filter(item => item.Metadata.Property.Tag == tag && item.IsSpendable())) {
                    int consume = Math.Min(remaining, ingredient.Amount - (beside?.Where(part => part.Uid == ingredient.Uid).Sum(part => part.Amount) ?? 0));
                    if (consume <= 0) {
                        continue;
                    }
                    plan.Add((ingredient.Uid, consume));
                    remaining -= consume;
                    if (remaining <= 0) {
                        break;
                    }
                }
                if (remaining > 0) {
                    return null;
                }
            }
            return plan;
        }
    }

    // Takes a plan's amounts from the bag in memory (the next save stores them).
    private bool Apply(IReadOnlyList<(long Uid, int Amount)>? plan) {
        if (plan == null) {
            return false;
        }
        foreach ((long uid, int amount) in plan) {
            if (!ConsumeInternal(uid, amount)) {
                Log.Error("Failed to consume item uid: {ItemUid}", uid);
                return false;
            }
        }
        return true;
    }

    // Takes a plan's amounts from the bag in memory, as Consume, and keeps what it took for PutBack: each stack with
    // the amount taken from it. Null when the bag does not hold the plan; nothing is taken then.
    public List<(Item Item, int Amount)>? ConsumeToPutBack(IReadOnlyList<(long Uid, int Amount)>? plan) {
        lock (session.Item) {
            if (plan == null) {
                return null;
            }
            var taken = new List<(Item Item, int Amount)>();
            foreach ((long uid, int amount) in plan) {
                Item? item = Get(uid);
                if (item == null || !ConsumeInternal(uid, amount)) {
                    PutBack(taken);
                    return null;
                }
                taken.Add((item, amount));
            }
            return taken;
        }
    }

    // Puts back what ConsumeToPutBack took, as it was taken (a paid move undone after its payment). A stack taken in
    // part gets its amount back first. Then a stack taken whole comes back as the same item, with its uid, binding
    // and expiry, in its slot (another free one when that is taken) and never merged into another stack. Its row is
    // still the character's, because the take was not stored; the delete list forgets it. It is no add: no
    // item_collect, item_add or item_exist count (it was the player's all along). Before, in the plan's order through
    // Add, a whole stack could merge into a stack still short of its part (its uid lost) and was counted as
    // collected. Never mailed: a mail is stored at once, and if the session's save then failed, the database held the
    // item twice. False when a stack could not be put back.
    public bool PutBack(IReadOnlyList<(Item Item, int Amount)> taken) {
        lock (session.Item) {
            bool all = true;
            foreach ((Item item, int amount) in taken) {
                if (Get(item.Uid) is { } held) {
                    held.Amount += amount;
                    session.Send(ItemInventoryPacket.UpdateAmount(held.Uid, held.Amount));
                    session.Quest.UpdateHeld(held.Id);
                }
            }
            foreach ((Item item, int _) in taken) {
                if (Get(item.Uid) != null) {
                    continue;
                }
                if (!tabs.TryGetValue(item.Inventory, out ItemCollection? items) || items.Add(item, stack: false).Count == 0) {
                    logger.Error("Item {ItemUid} ({ItemId} x{Amount}) of {CharacterId} not put back", item.Uid, item.Id, item.Amount, session.CharacterId);
                    all = false;
                    continue;
                }
                Forget(item.Uid);
                session.Send(ItemInventoryPacket.Add(item));
                session.Quest.UpdateHeld(item.Id);
            }
            return all;
        }
    }

    // Takes a plan's amounts from the bag and stores their rows at once, in one purchase save (with the currency) or
    // not at all: left to the session save, a crash after the use's gift was stored kept the box, key or ticket, which
    // then gave it again. For a use that gives new items, StoredGift stores them in the same transaction. Memory
    // follows once the save is committed. False when the plan is null or the save is refused, or when a stack left the
    // bag before the commit (TakeStored): nothing is taken then, and the caller gives nothing.
    public bool ConsumeNow(IReadOnlyList<(long Uid, int Amount)>? parts) {
        if (parts == null || parts.Count == 0) {
            return false;
        }
        List<(long Uid, int Amount)> plan = MergeTake(parts);
        bool taken = false;
        var held = new List<int>();
        if (!session.TrySavePurchase(db => {
                if (!SaveTaken(db, plan)) {
                    return false;
                }
                // Under the account lock, so no session save between the commit and memory writes the old amount.
                db.AfterCommit(() => taken = TakeStored(plan, held));
                return true;
            })) {
            return false;
        }
        // The held counts after the save, which no longer holds the account lock: a quest they complete stores
        // itself with a purchase save of its own (QuestManager.Complete).
        UpdateHeld(held);
        return taken;
    }

    // Takes amount of a stack for a use that already went out (a chat line), stored at once. A refused save does not give
    // the use for nothing: the amount is taken in memory then, and the next session save stores it. False when the stack
    // is not there or too small.
    public bool ConsumeAtOnce(long uid, int amount) {
        return ConsumeNow([(uid, amount)]) || Consume(uid, amount);
    }

    // A uid named more than once (a craft's materials and its scroll from one stack) is taken once, the amounts
    // summed, so the stored check sees the whole take against the stack.
    public static List<(long Uid, int Amount)> MergeTake(IReadOnlyList<(long Uid, int Amount)> parts) {
        return parts.GroupBy(part => part.Uid).Select(group => (group.Key, group.Sum(part => part.Amount))).ToList();
    }

    // Writes the plan's stacks as the take leaves them (SaveConsumed); false when the bag does not hold one of them.
    public bool SaveTaken(GameStorage.Request db, IReadOnlyList<(long Uid, int Amount)> plan) {
        return plan.All(part => SaveConsumed(db, part.Uid, part.Amount));
    }

    // Takes the plan from the bag in memory once SaveTaken committed, all of it or none. None (false, logged) when a
    // stack left the bag between its save and the commit (the bag lock is not held across the transaction): the place
    // it went to keeps it and writes it with its next save, the stacks still here are written back now, and the caller
    // gives nothing, so what is kept does not give it a second time.
    public bool TakeStored(IReadOnlyList<(long Uid, int Amount)> plan, List<int> held) {
        lock (session.Item) {
            if (plan.All(part => Get(part.Uid) is { } item && !item.IsExpired() && item.Amount >= part.Amount)) {
                return plan.All(part => ConsumeStored(part.Uid, part.Amount, held));
            }
            Item[] kept = plan.Select(part => Get(part.Uid)).OfType<Item>().ToArray();
            using GameStorage.Request db = session.GameStorage.Context();
            bool written = kept.Length == 0 || SaveRows(db, kept, []);
            logger.Error("A stored take of {Uids} was not taken from the bag of {CharacterId}; nothing given (stacks kept written: {Written})",
                string.Join(",", plan.Select(part => part.Uid)), session.CharacterId, written);
            return false;
        }
    }

    // The held counts of quests for the items a ConsumeStored with a held list took (once per item id).
    public void UpdateHeld(IEnumerable<int> itemIds) {
        foreach (int itemId in itemIds.Distinct()) {
            session.Quest.UpdateHeld(itemId);
        }
    }

    // The materials of a mastery craft as the client counts them before it sends the craft (CMasteryManager,
    // FUN_140b6d470): a row with a tag by its tag, every item of the tag (GetItemCountByTag(tag, 0)), a row without
    // one by its id (FUN_140a5f180(id, 0)), both at any rarity. The row's rarity is not tested. Locked and expired
    // items are not taken. Each row reserves what it takes, so two rows matching one stack cannot both be paid by it.
    public bool ConsumeCraftIngredients(IReadOnlyList<ItemComponent> ingredients) {
        lock (session.Item) {
            Dictionary<long, int>? reserved = PickCraftIngredients(ingredients);
            if (reserved == null) {
                return false;
            }

            foreach ((long uid, int amount) in reserved) {
                if (!ConsumeInternal(uid, amount)) {
                    Log.Error("Failed to consume craft material uid: {ItemUid}", uid);
                    return false;
                }
            }
            return true;
        }
    }

    // The stacks ConsumeCraftIngredients takes the ingredients from (uid, amount), nothing taken; null when the bag
    // does not hold them all. For a craft that stores the take (SaveConsumed) before it gives its product.
    public Dictionary<long, int>? PickCraftIngredients(IReadOnlyList<ItemComponent> ingredients) {
        lock (session.Item) {
            var reserved = new Dictionary<long, int>();
            foreach (ItemComponent ingredient in ingredients) {
                IEnumerable<Item> items = ingredient.Tag != ItemTag.None ? Find(ingredient.Tag) : Find(ingredient.ItemId);
                int remaining = ingredient.Amount;
                foreach (Item item in items) {
                    if (remaining <= 0) {
                        break;
                    }
                    if (!item.IsSpendable()) {
                        continue;
                    }
                    int taken = reserved.GetValueOrDefault(item.Uid);
                    int consume = Math.Min(remaining, item.Amount - taken);
                    if (consume <= 0) {
                        continue;
                    }
                    reserved[item.Uid] = taken + consume;
                    remaining -= consume;
                }
                if (remaining > 0) {
                    return null;
                }
            }
            return reserved;
        }
    }

    // keepUid: an item that is not a material (an upgrade's target, taken on its own). taken: gets a copy of each part
    // taken (no uid, the amount taken from that stack), so a caller can give the price back.
    public bool ConsumeItemComponents(IReadOnlyList<ItemComponent> components, int quantityMultiplier = 1, long keepUid = 0, List<Item>? taken = null) {
        lock (session.Item) {
            IReadOnlyList<(long Uid, int Amount)>? plan = PlanItemComponents(components, quantityMultiplier, keepUid);
            if (plan == null) {
                return false;
            }
            foreach ((long uid, int amount) in plan) {
                Item? part = taken == null ? null : tabs.Values.FirstOrDefault(collection => collection.Contains(uid))?.Get(uid)?.Clone(newRow: true);
                if (!ConsumeInternal(uid, amount)) {
                    Log.Error("Failed to consume item uid: {ItemUid}", uid);
                    return false;
                }
                if (part != null) {
                    part.Amount = amount;
                    taken!.Add(part);
                }
            }
            return true;
        }
    }

    // The stacks ConsumeItemComponents takes and how many of each, or null when the bag does not hold them all. A row
    // with a tag takes from the items of every row with that tag, one without from its id (at the row's rarity, any
    // when below 0). Each row reserves what it takes, so two rows matching one stack cannot both be paid by it (they
    // were checked one by one and then taken in turn, so the second take failed with the first one done).
    public IReadOnlyList<(long Uid, int Amount)>? PlanItemComponents(IReadOnlyList<ItemComponent> components, int quantityMultiplier = 1, long keepUid = 0) {
        lock (session.Item) {
            var materialsByTag = new Dictionary<ItemTag, List<Item>>();
            foreach (ItemComponent ingredient in components) {
                IEnumerable<Item> found = Find(ingredient.ItemId, ingredient.Rarity).Where(item => item.IsSpendable() && item.Uid != keepUid);
                if (materialsByTag.TryGetValue(ingredient.Tag, out List<Item>? value)) {
                    value.AddRange(found);
                } else {
                    materialsByTag.Add(ingredient.Tag, found.ToList());
                }
            }

            var reserved = new Dictionary<long, int>();
            var plan = new List<(long Uid, int Amount)>();
            foreach (ItemComponent ingredient in components) {
                IEnumerable<Item> materials = ingredient.Tag != ItemTag.None
                    ? materialsByTag[ingredient.Tag]
                    : Filter(item => item.IsSpendable() && item.Uid != keepUid && item.Id == ingredient.ItemId && (ingredient.Rarity < 0 || item.Rarity == Item.ClientRarity(item.Metadata, ingredient.Rarity)));
                int remaining = ingredient.Amount * quantityMultiplier;
                foreach (Item material in materials) {
                    if (remaining <= 0) {
                        break;
                    }
                    int taken = reserved.GetValueOrDefault(material.Uid);
                    int consume = Math.Min(remaining, material.Amount - taken);
                    if (consume <= 0) {
                        continue;
                    }
                    reserved[material.Uid] = taken + consume;
                    remaining -= consume;
                }
                if (remaining > 0) {
                    return null;
                }
            }
            foreach ((long uid, int amount) in reserved) {
                plan.Add((uid, amount));
            }
            return plan;
        }
    }

    public void Sort(InventoryType type, bool removeExpired = false, bool mergeStacks = false) {
        lock (session.Item) {
            if (!tabs.TryGetValue(type, out ItemCollection? items)) {
                session.Send(ItemInventoryPacket.Error(s_item_err_not_active_tab));
                return;
            }

            if (removeExpired) {
                // A locked item is kept even when expired: the lock is the player's guard against losing it.
                List<Item> toRemove = items.Where(item => item.IsExpired() && !item.IsLocked).ToList();
                foreach (Item item in toRemove) {
                    if (items.Remove(item.Uid, out Item? removed)) {
                        Discard(removed);
                    }
                }
            }

            if (mergeStacks) {
                // Emptied stacks are deleted at the inventory save; they were merged, not destroyed, so no
                // item_destroy. As in KMS2, an emptied stack is removed and a changed one updated before the
                // tab is reloaded.
                Dictionary<long, int> amounts = items.ToDictionary(item => item.Uid, item => item.Amount);
                IList<Item> merged = items.MergeStacks();
                Item[] changed = items.Where(item => amounts[item.Uid] != item.Amount).ToArray();
                Joined(merged.Concat(changed));
                foreach (Item emptied in merged) {
                    delete.Add(emptied);
                    session.Send(ItemInventoryPacket.Remove(emptied.Uid));
                }
                foreach (Item item in changed) {
                    session.Send(ItemInventoryPacket.UpdateAmount(item.Uid, item.Amount));
                }
            }

            items.Sort();

            session.Send(ItemInventoryPacket.Reset(type));
            foreach (ImmutableList<Item> batch in items.Batch(BATCH_SIZE)) {
                session.Send(ItemInventoryPacket.LoadTab(type, batch));
            }
        }
    }

    // Whether a tab has room for that many more slots.
    public bool CanExpand(InventoryType type, int slots) {
        lock (session.Item) {
            session.Player.Value.Unlock.Expand.TryGetValue(type, out short expanded);
            return tabs.TryGetValue(type, out ItemCollection? items) && slots % 6 == 0 && expanded + slots <= MaxExpandSize(type)
                && BaseSize(type) + expanded + slots > items.Size;
        }
    }

    // The Meret expansion of the bag window (charge: true) costs InventoryExpandPrice1Row and ends with
    // ExpandComplete, which shows s_msg_expand_inven_complete. An expansion coupon (item function ExpandInven) costs
    // nothing: the client asks with the plain item-use box, no price in it, and the ItemUse answer shows the same
    // message, so no ExpandComplete is sent for it.
    public bool Expand(InventoryType type, int expandRowCount = Constant.InventoryExpandRowCount, bool charge = true, Item? coupon = null) {
        // if expandRowCount is not divisible by 6, return false
        if (expandRowCount % 6 != 0) {
            return false;
        }

        short newExpand;
        lock (session.Item) {
            if (!tabs.TryGetValue(type, out ItemCollection? items)) {
                session.Send(ItemInventoryPacket.Error(s_item_err_not_active_tab));
                return false;
            }

            session.Player.Value.Unlock.Expand.TryGetValue(type, out short expanded);
            newExpand = (short) (expanded + expandRowCount);
            if (newExpand > MaxExpandSize(type)) {
                // There is client side validation for this, but if the server side limits mismatch, use this error.
                session.Send(NoticePacket.MessageBox(StringCode.s_inventory_err_expand_max));
                return false;
            }

            short size = (short) (BaseSize(type) + newExpand);
            if (!charge && coupon == null) {
                if (!items.Expand(size)) {
                    return false;
                }
                session.Player.Value.Unlock.Expand[type] = newExpand;
                session.Send(ItemInventoryPacket.ExpandCount(type, newExpand));
                return true;
            }
            if (size <= items.Size) {
                return false;
            }
        }

        // The merets or the coupon and the slots are stored together, outside the bag lock (the purchase save takes the
        // account lock first). Before, they waited in memory: any store of the wallet meanwhile wrote the merets alone,
        // and a crash before the next session save then lost the slots. A coupon's slots were written by such a store
        // while the coupon was still in the bag's rows.
        bool Save(GameStorage.Request db) => db.SaveInventoryExpand(session.Player.Value, type, (short) expandRowCount);
        // Under the account lock: a session save after it writes the new count.
        void Set() {
            lock (session.Item) {
                session.Player.Value.Unlock.Expand[type] = newExpand;
                tabs[type].Expand((short) (BaseSize(type) + newExpand));
            }
        }
        if (coupon != null) {
            if (!StoredGift.Give(session, [], [(coupon.Uid, 1)], Save, Set,
                    writeBack: db => db.SaveInventoryExpand(session.Player.Value, type, (short) -expandRowCount))) {
                session.Send(ItemInventoryPacket.Error(s_err_inventory));
                return false;
            }
            session.Send(ItemInventoryPacket.ExpandCount(type, newExpand));
            return true;
        }

        long price = Constants.InventoryExpandPrice1Row;
        if (!session.Currency.TryTakeMeret(price, notify: false)) {
            session.Send(ItemInventoryPacket.Error(s_cannot_charge_merat));
            return false;
        }
        if (!StoredGift.Give(session, [], alsoSave: Save, afterCommit: Set, undo: () => session.Currency.ReturnMeret(price))) {
            session.Send(ItemInventoryPacket.Error(s_err_inventory));
            return false;
        }
        session.Currency.NotifyMeretTaken(price);
        session.Send(ItemInventoryPacket.ExpandCount(type, newExpand));
        session.Send(ItemInventoryPacket.ExpandComplete());
        return true;
    }

    public short FreeSlots(InventoryType type) {
        lock (session.Item) {
            return !tabs.TryGetValue(type, out ItemCollection? items) ? (short) 0 : items.OpenSlots;
        }
    }

    public short TotalSlots(InventoryType type) {
        lock (session.Item) {
            return !tabs.TryGetValue(type, out ItemCollection? items) ? (short) 0 : items.Size;
        }
    }

    public Item? Get(long uid, InventoryType? type = null) {
        lock (session.Item) {
            if (type != null) {
                return tabs[(InventoryType) type].Get(uid);
            }

            return tabs.Values.FirstOrDefault(collection => collection.Contains(uid))?.Get(uid);
        }
    }

    // Takes the survival match items (SurvivalItemRules.IsMatchOnly) out of the inventory with the normal remove packet,
    // for the death drop at the body (SurvivalGameField). Chosen here.
    public List<Item> TakeSurvivalItems() {
        lock (session.Item) {
            var taken = new List<Item>();
            foreach (Item item in SurvivalItemRules.MatchOnlyItems(tabs.Values.SelectMany(tab => tab))) {
                if (RemoveInternal(item.Uid, -1, out Item? removed)) {
                    taken.Add(removed);
                }
            }
            return taken;
        }
    }

    // Deletes the survival match items (SurvivalItemRules) on entering a field whose survival element calls for it,
    // with the normal remove packet and one log line per item. Chosen here.
    public int ClearSurvivalItems(MapMetadataSurvival? survival, int mapId, bool inRunningGame = false) {
        string? reason = SurvivalItemRules.ClearReason(survival, inRunningGame);
        if (reason == null) {
            return 0;
        }
        lock (session.Item) {
            int count = 0;
            foreach (Item item in SurvivalItemRules.MatchOnlyItems(tabs.Values.SelectMany(tab => tab))) {
                int amount = item.Amount;
                if (!RemoveInternal(item.Uid, -1, out Item? removed)) {
                    continue;
                }
                if (removed.Uid != 0) {
                    delete.Add(removed);
                }
                count++;
                logger.Information("Survival item deleted: character {CharacterId}, item {ItemId}, uid {ItemUid}, amount {Amount}, map {MapId}: {Reason}",
                    session.CharacterId, removed.Id, removed.Uid, amount, mapId, reason);
            }
            return count;
        }
    }

    public IList<Item> Filter(Func<Item, bool> condition, InventoryType? type = null) {
        lock (session.Item) {
            if (type != null) {
                return tabs[(InventoryType) type].Where(condition).ToList();
            }

            return tabs.Values.SelectMany(tab => tab.Where(condition)).ToList();
        }
    }

    public IEnumerable<Item> Find(int id, int rarity = -1) {
        lock (session.Item) {
            if (!session.ItemMetadata.TryGet(id, out ItemMetadata? metadata)) {
                yield break;
            }

            // Every copy of an id the played client ranks is held at that rank (Item.ClientRarity), so a row naming
            // the id at another rarity (KR: the exchange recipe scrolls 36000386-36000390 at 3, client rank 4) means it.
            if (rarity >= 0) {
                rarity = Item.ClientRarity(metadata, rarity);
            }
            InventoryType type = metadata.Inventory();
            if (!tabs.TryGetValue(type, out ItemCollection? items)) {
                session.Send(ItemInventoryPacket.Error(s_item_err_not_active_tab));
                yield break;
            }

            foreach (Item item in items) {
                if (item.Id != id) continue;
                if (rarity != -1 && item.Rarity != rarity) continue;
                if (item.IsExpired()) continue;

                yield return item;
            }
        }
    }

    // The amount of a tag Consume(IngredientInfo) can take: no locked or unlocking item. A price check must count this,
    // or the meso is taken before Consume refuses.
    public long SpendableCount(ItemTag itemTag) {
        lock (session.Item) {
            return Find(itemTag).Where(item => item.IsSpendable()).Sum(item => (long) item.Amount);
        }
    }

    public IEnumerable<Item> Find(ItemTag itemTag) {
        lock (session.Item) {
            foreach ((InventoryType type, ItemCollection items) in tabs) {
                foreach (Item item in items) {
                    if (item.IsExpired()) continue;
                    if (item.Metadata.Property.Tag != itemTag) continue;
                    yield return item;
                }
            }
        }
    }

    public void Clear(InventoryType tab) {
        lock (session.Item) {
            if (!tabs.TryGetValue(tab, out ItemCollection? items)) {
                session.Send(ItemInventoryPacket.Error(s_item_err_not_active_tab));
                return;
            }

            foreach (Item item in items.ToArray()) {
                // One whose merge could not be stored stays in the bag, so its row is not given up either.
                if (Remove(item.Uid, out Item? removed, item.Amount)) {
                    Discard(removed);
                }
            }
        }
    }

    #region Internal (No Locks)
    private bool RemoveInternal(long uid, int amount, [NotNullWhen(true)] out Item? removed, bool notify = true, long splitOwner = 0) {
        session.StateChanged();
        ItemCollection? items = tabs.Values.FirstOrDefault(collection => collection.Contains(uid));
        if (items == null || amount == 0) {
            removed = null;
            return false;
        }

        if (amount > 0) {
            Item? item = items.Get(uid);
            if (item == null || item.Amount < amount) {
                session.Send(ItemInventoryPacket.Error(s_item_err_invalid_count));
                removed = null;
                return false;
            }

            // Otherwise, we would just do a full remove.
            if (item.Amount > amount) {
                if (!StoreJoined(item)) {
                    removed = null;
                    return false;
                }
                using GameStorage.Request db = session.GameStorage.Context();
                removed = db.SplitItem(splitOwner, item, amount);
                if (removed == null) {
                    return false;
                }
                item.Amount -= amount;

                session.Send(ItemInventoryPacket.UpdateAmount(uid, item.Amount));
                session.Quest.UpdateHeld(item.Id);
                return true;
            }
        }

        // Full remove of item
        if (items.Get(uid) is { } leaving && !StoreJoined(leaving)) {
            removed = null;
            return false;
        }
        if (items.Remove(uid, out removed)) {
            // It leaves the bag to a new owner (the caller writes it there), so an entry of its uid left on the
            // delete list must not write the row to owner 0 at the next save.
            Forget(uid);
            if (notify) {
                session.Send(ItemInventoryPacket.Remove(uid));
            }
            session.Quest.UpdateHeld(removed.Id);
            return true;
        }

        return false;
    }

    // held: when given, the item id is added to it instead of updating the quests' held counts (the caller does it
    // once no purchase save holds the account lock).
    private bool ConsumeInternal(long uid, int amount, bool commit = false, List<int>? held = null) {
        session.StateChanged();
        ItemCollection? items = tabs.Values.FirstOrDefault(collection => collection.Contains(uid));
        if (items == null || amount == 0) {
            return false;
        }

        if (amount > 0) {
            Item? item = items.Get(uid);
            if (item == null || item.IsExpired() || item.Amount < amount) {
                return false;
            }

            // Otherwise, we would just do a full remove.
            if (item.Amount > amount) {
                item.Amount -= amount;

                session.Send(ItemInventoryPacket.UpdateAmount(uid, item.Amount));
                if (held != null) {
                    held.Add(item.Id);
                } else {
                    session.Quest.UpdateHeld(item.Id);
                }
                return true;
            }
        }

        // Full remove of item
        if (items.Remove(uid, out Item? removed)) {
            Discard(removed, commit);
            session.Send(ItemInventoryPacket.Remove(uid));
            if (held != null) {
                held.Add(removed.Id);
            } else {
                session.Quest.UpdateHeld(removed.Id);
            }
            return true;
        }

        return false;
    }
    #endregion

    public void Discard(Item item, bool commit = false) {
        // Only discard items that need to be saved to DB.
        if (item.Uid == 0) {
            return;
        }

        // Under the bag lock: the field thread's adds (a currency or medal item) and the save use the list too, and an
        // entry added at the same time as one of theirs could be lost (its row then stayed the character's).
        lock (session.Item) {
            if (commit) {
                DeleteNow(item);
            } else {
                delete.Add(item);
            }
            CountDestroyed(item);
        }
    }

    // Writes item's row to owner 0 at once. A write that fails puts it on the delete list, so the next bag save
    // writes it again: a row made for a failed add stayed the character's at slot -1 when its undo failed too, while
    // the caller mailed or dropped the item as a new row, and the next load gave the item a second time. Chosen
    // here: a crash before that save still leaves the row.
    private void DeleteNow(Item item) {
        lock (session.Item) {
            using GameStorage.Request db = session.GameStorage.Context();
            if (!SaveRows(db, [], [item])) {
                logger.Error("Item {ItemId} x{Amount}: row {Uid} not written to owner 0; written again at the next save", item.Id, item.Amount, item.Uid);
                delete.Add(item);
            }
        }
    }

    // Discard for an item given as something else (a currency, a medal): with commit and a row, the row must reach
    // owner 0 before the item is given; a failed write is logged and nothing is given or listed.
    private bool UseUp(Item item, bool commit) {
        if (!commit || item.Uid == 0) {
            Discard(item);
            return true;
        }
        using (GameStorage.Request db = session.GameStorage.Context()) {
            if (!db.SaveItems(0, item)) {
                logger.Error("Item {ItemId} x{Amount}: row {Uid} not written to owner 0; not given", item.Id, item.Amount, item.Uid);
                return false;
            }
        }
        CountDestroyed(item);
        return true;
    }

    // Counted once the session's store has given its lock back (GameSession.AfterStore), at once outside one: a
    // stack's last ones are taken in a store's AfterCommit (ConsumeStored), and a quest or trophy the count fills
    // starts a store of its own, which was refused there.
    internal void CountDestroyed(Item item) {
        if (item.Type is { IsSkin: false, IsHair: false, IsDecal: false, IsEar: false, IsFace: false }) {
            session.AfterStore(() => {
                lock (session.Item) {
                    session.ConditionUpdate(ConditionType.item_destroy, codeLong: item.Id);
                }
            });
        }
    }

    private void Forget(long uid) {
        if (uid != 0) {
            delete.RemoveAll(item => item.Uid == uid);
        }
    }

    private void Joined(IEnumerable<Item> items) {
        joins++;
        foreach (Item item in items) {
            joined[item] = joins;
        }
    }

    // The bag's writes of single rows go through here: held to the character, dropped to owner 0, in one save. When one of
    // them took part in a merge the database does not have yet, every item of such a merge is written with it: a stack's
    // new amount and the rows it took in are stored together or not at all. In a transaction, a row written before in it
    // stays as it was written (a take of several stacks lowers one after the other, memory follows at the commit). One
    // that merged again since (another thread) can be neither left nor written anew without losing a part, so the
    // write is refused and with it the transaction.
    // Under the bag lock, which comes after the account lock a purchase save holds.
    private bool SaveRows(GameStorage.Request db, Item[] held, Item[] dropped) {
        Dictionary<long, long> rows = requestRows.GetOrCreateValue(db);
        KeyValuePair<Item, long>[] merges = [];
        if (joined.Count > 0 && held.Concat(dropped).Any(joined.ContainsKey)) {
            if (joined.Any(entry => rows.TryGetValue(entry.Key.Uid, out long join) && join != entry.Value)) {
                logger.Error("Items {Uids}: a stack written in this store merged again before its end, nothing stored", string.Join(",", held.Concat(dropped).Select(item => item.Uid)));
                return false;
            }
            merges = joined.Where(entry => !rows.ContainsKey(entry.Key.Uid)).ToArray();
        }
        Item[] others = merges.Select(entry => entry.Key).Where(item => !held.Contains(item) && !dropped.Contains(item)).ToArray();
        held = [..held, ..others.Where(Holds)];
        Item[] emptied = others.Where(delete.Contains).ToArray();
        if (!db.SaveItems(session.CharacterId, held, [..dropped, ..emptied])) {
            return false;
        }
        foreach (Item item in held.Concat(dropped).Concat(emptied)) {
            rows[item.Uid] = joined.GetValueOrDefault(item);
        }
        SettleJoined(db, merges, emptied);
        // At once without a transaction: the next write of the same request takes a later merge along whole.
        db.AfterEnd(() => requestRows.Remove(db), () => requestRows.Remove(db));
        return true;
    }

    // Once db's writes are kept, the merges it wrote are no longer waiting; one that went on meanwhile still is.
    private void SettleJoined(GameStorage.Request db, KeyValuePair<Item, long>[] merges, Item[] emptied) {
        if (merges.Length == 0) {
            return;
        }
        db.AfterCommit(() => {
            lock (session.Item) {
                foreach ((Item item, long join) in merges) {
                    if (joined.TryGetValue(item, out long last) && last == join) {
                        joined.Remove(item);
                    }
                }
                foreach (Item item in emptied.Where(item => !Holds(item))) {
                    delete.Remove(item);
                }
            }
        });
    }

    private bool Holds(Item item) => ReferenceEquals(tabs.Values.FirstOrDefault(tab => tab.Contains(item.Uid))?.Get(item.Uid), item);

    // Before an item leaves the bag, or is split: its merges are stored, as its row goes on without the bag's. Writes
    // nothing for an item without one. False when they could not be stored: the item stays then.
    private bool StoreJoined(Item item) {
        if (!joined.ContainsKey(item)) {
            return true;
        }
        using GameStorage.Request db = session.GameStorage.Context();
        if (SaveRows(db, [item], [])) {
            return true;
        }
        logger.Error("Item {Uid} ({ItemId} x{Amount}) stays in the bag: its merge was not stored", item.Uid, item.Id, item.Amount);
        return false;
    }

    // Writes one item of the bag as it is now (SaveRows), for a caller that needs its row up to date.
    public bool SaveHeld(GameStorage.Request db, Item item) {
        lock (session.Item) {
            return SaveRows(db, [item], []);
        }
    }

    // The stacks ConsumeItemComponents([itemId at rarity, amount]) would take, in its order, each with the amount taken
    // from it and its rarity, without taking them; null when the bag holds fewer. For a payment whose rows are written
    // in the purchase's transaction (SaveConsumed per stack, ConsumeStored once it committed).
    public List<(long Uid, int Amount, int Rarity)>? PlanConsume(int itemId, int rarity, int amount) {
        lock (session.Item) {
            var plan = new List<(long Uid, int Amount, int Rarity)>();
            int remaining = amount;
            foreach (Item item in Filter(item => item.IsSpendable() && item.Id == itemId && (rarity < 0 || item.Rarity == Item.ClientRarity(item.Metadata, rarity)))) {
                if (remaining <= 0) {
                    break;
                }
                int take = Math.Min(remaining, item.Amount);
                plan.Add((item.Uid, take, item.Rarity));
                remaining -= take;
            }
            return remaining > 0 ? null : plan;
        }
    }

    // The bag stacks a quest's completion takes for its items (QuestRules.ItemsTaken: each item once), over as many
    // stacks as the amount needs, the one worth least to the player first: the lower rarity, then the bound one, then the one
    // that expires first, then bag order. Null when the bag does not hold one of them in full; with partial, what it holds.
    public IReadOnlyList<(long Uid, int Amount)>? PlanQuestItems(IEnumerable<(int ItemId, int Amount)> wanted, bool partial) {
        lock (session.Item) {
            var plan = new List<(long Uid, int Amount)>();
            foreach ((int itemId, int amount) in wanted) {
                int remaining = amount;
                foreach (Item item in Filter(item => item.Id == itemId && item.IsSpendable())
                             .OrderBy(item => item.Rarity)
                             .ThenBy(item => item.Transfer?.Binding == null)
                             .ThenBy(item => item.ExpiryTime > 0 ? item.ExpiryTime : long.MaxValue)) {
                    if (remaining <= 0) {
                        break;
                    }
                    int take = Math.Min(remaining, item.Amount);
                    plan.Add((item.Uid, take));
                    remaining -= take;
                }
                if (remaining > 0 && !partial) {
                    return null;
                }
            }
            return plan;
        }
    }

    // Writes the row of bag item uid as Consume(uid, amount) leaves it (the stack's lower amount, or the last ones given
    // up: owner 0, as Save stores a removed item), in db's transaction; memory is not changed. For a use whose other
    // rows are stored at once (a worn lapenshard, a stored wedding hall): the caller calls ConsumeStored once db
    // committed. False when the bag does not hold amount of it.
    public bool SaveConsumed(GameStorage.Request db, long uid, int amount) {
        lock (session.Item) {
            Item? item = tabs.Values.FirstOrDefault(collection => collection.Contains(uid))?.Get(uid);
            if (item == null || amount <= 0 || item.IsExpired() || item.Amount < amount) {
                return false;
            }
            if (item.Amount == amount) {
                return SaveRows(db, [], [item]);
            }
            item.Amount -= amount;
            try {
                return SaveRows(db, [item], []);
            } finally {
                item.Amount += amount;
            }
        }
    }

    // Consume(uid, amount) after SaveConsumed(db, uid, amount) committed: the row is already stored as this leaves it.
    // A stack's lower amount is the amount the next bag save writes again (the same value, not a second decrement); the
    // last ones given up are not put on the delete list, since their row is at owner 0 already.
    // held: called in an AfterCommit (still under the account lock), the taken item's id is added to it and the caller
    // updates the held counts after the save (UpdateHeld): a quest they complete starts a purchase save of its own.
    public bool ConsumeStored(long uid, int amount, List<int>? held = null) {
        lock (session.Item) {
            Item? item = tabs.Values.FirstOrDefault(collection => collection.Contains(uid))?.Get(uid);
            bool last = item != null && item.Amount == amount;
            if (!ConsumeInternal(uid, amount, held: held)) {
                return false;
            }
            if (last) {
                Forget(uid);
            }
            return true;
        }
    }

    // The list keeps what this save wrote until the save is kept: an entry is taken off once its write to owner 0 is
    // committed (at once without a transaction, at the commit of the session save's transaction), so a save that fails
    // or is rolled back writes it again next time. Before, the list was never emptied. Chosen here: an entry is taken
    // off by reference, so the same item put on the list again between this save and its commit is taken off too.
    // The bag lock is not held from this save to the commit of the session save's transaction: an item of the list
    // that came back to the bag in that time (an add without commit) has its owner-0 write committed while the bag
    // holds it, so its row is written back to the character right after the commit. Before, the row stayed owner 0
    // until the next save, and a crash in that time lost the item. Chosen here: a crash between the commit and that
    // write still loses it, and a failed write is logged and left to the next save.
    public void Save(GameStorage.Request db) => SaveBeside(db, new HashSet<long>());

    // Save without the items of written: the caller's transaction wrote them as they will be, not as memory has them.
    // False when a write was refused.
    public bool SaveBeside(GameStorage.Request db, IReadOnlySet<long> written) {
        lock (session.Item) {
            Item[] discarded = delete.ToArray();
            bool saved = true;
            if (discarded.Length > 0 && (saved = db.SaveItems(0, discarded))) {
                long[] emptied = discarded.Where(item => item.Amount == 0).Select(item => item.Uid).Distinct().ToArray();
                db.AfterCommit(() => {
                    // Emptied stacks (merged away) are deleted, not left at owner 0 for the sweep of unowned rows. Once the
                    // owner-0 writes are committed, with a request of its own: a failed delete (a deadlock rolls back
                    // the whole transaction it runs in) leaves the rows at owner 0 and cannot touch the save.
                    // A failure is logged by the delete.
                    if (emptied.Length > 0) {
                        using GameStorage.Request own = session.GameStorage.Context();
                        own.DeleteEmptiedItems(emptied);
                    }
                    lock (session.Item) {
                        var back = new List<Item>();
                        foreach (Item item in discarded) {
                            delete.Remove(item);
                            if (Get(item.Uid) is { } held && !delete.Any(entry => entry.Uid == item.Uid)) {
                                back.Add(held);
                            }
                        }
                        if (back.Count == 0) {
                            return;
                        }
                        using GameStorage.Request again = session.GameStorage.Context();
                        if (!again.SaveItems(session.CharacterId, back.ToArray())) {
                            logger.Error("Items {Uids}: back in the bag, rows left owner 0 until the next save", string.Join(",", back.Select(item => item.Uid)));
                        }
                    }
                });
            }
            foreach (ItemCollection tab in tabs.Values) {
                saved &= db.SaveItems(session.CharacterId, tab.Where(item => !written.Contains(item.Uid)).ToArray());
            }
            if (saved) {
                SettleJoined(db, joined.ToArray(), []);
            }
            return saved;
        }
    }

    public string Print(InventoryType type) {
        lock (session.Item) {
            if (!tabs.TryGetValue(type, out ItemCollection? items)) {
                return $"Inventory {type} not found.";
            }

            var sb = new StringBuilder();
            sb.AppendLine($"Inventory {type}:");
            foreach (Item item in items) {
                sb.AppendLine($"- {item.Id} [{item.Metadata.Name}] (Amount: {item.Amount}, Slot: {item.Slot}, Expiry: {item.ExpiryTime}, Rarity: {item.Rarity}, Tag: {item.Metadata.Property.Tag})");
            }
            sb.AppendLine($"Total Items: {items.Count}, Open Slots: {items.OpenSlots}, Size: {items.Size}");
            return sb.ToString();
        }
    }
}
