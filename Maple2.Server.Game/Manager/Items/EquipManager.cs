using System.Collections.Concurrent;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Manager.Items;

public class EquipManager {
    private readonly GameSession session;

    public readonly ConcurrentDictionary<EquipSlot, Item> Gear;
    public readonly ConcurrentDictionary<EquipSlot, Item> Outfit;
    // The second outfit tab (the client's equip kind 2).
    public readonly ConcurrentDictionary<EquipSlot, Item> Outfit2;
    public readonly ConcurrentDictionary<BadgeType, Item> Badge;

    private readonly List<Item> delete = [];
    // Loaded as worn in a slot another item is worn in (LoadWorn), until TakeOverlapping.
    private readonly List<Item> sameSlot = [];

    public EquipManager(GameStorage.Request db, GameSession session) {
        this.session = session;

        Gear = new ConcurrentDictionary<EquipSlot, Item>();
        Outfit = new ConcurrentDictionary<EquipSlot, Item>();
        Outfit2 = new ConcurrentDictionary<EquipSlot, Item>();
        Badge = new ConcurrentDictionary<BadgeType, Item>();

        // Load from DB
        foreach ((ItemGroup tab, List<Item> items) in db.GetItemGroups(session.CharacterId, ItemGroup.Gear, ItemGroup.Outfit, ItemGroup.Outfit2, ItemGroup.Badge)) {
            foreach (Item item in items) {
                EquipSlot equipSlot = item.EquipSlot();

                switch (tab) {
                    case ItemGroup.Gear:
                        if (equipSlot is EquipSlot.Unknown) {
                            delete.Add(item);
                            continue;
                        }
                        LoadWorn(Gear, equipSlot, item);
                        break;
                    case ItemGroup.Outfit:
                        if (equipSlot is EquipSlot.Unknown) {
                            delete.Add(item);
                            continue;
                        }
                        LoadWorn(Outfit, equipSlot, item);
                        break;
                    case ItemGroup.Outfit2:
                        if (equipSlot is EquipSlot.Unknown) {
                            delete.Add(item);
                            continue;
                        }
                        LoadWorn(Outfit2, equipSlot, item);
                        break;
                    case ItemGroup.Badge:
                        if (item.Badge != null) {
                            if (Badge.TryGetValue(item.Badge.Type, out Item? hidden)) {
                                sameSlot.Add(hidden);
                            }
                            Badge[item.Badge.Type] = item;
                        }
                        break;
                }
            }
        }
    }

    // Two rows can be worn in one slot (an item that could not be taken off at a login keeps its row, and another was
    // put on since). One is worn and the other comes off (TakeOverlapping); it was in no list, so the player never saw
    // it again. The later row is worn, as before, but an overall or a two-handed weapon gives way to a one-slot item.
    // A second hair, face, face decoration or ears is no item of the bag and stays out, as before.
    private void LoadWorn(ConcurrentDictionary<EquipSlot, Item> equips, EquipSlot slot, Item item) {
        if (!equips.TryGetValue(slot, out Item? other)) {
            equips[slot] = item;
            return;
        }

        bool otherStays = item.Metadata.SlotNames.Length > 1 && other.Metadata.SlotNames.Length == 1;
        equips[slot] = otherStays ? other : item;
        if (!FittingDollRules.BodyPart(item.Metadata.SlotNames)) {
            sameSlot.Add(otherStays ? item : other);
        }
    }

    public Item? Get(long itemUid) {
        return Gear.Values.FirstOrDefault(item => item.Uid == itemUid)
               ?? Outfit.Values.FirstOrDefault(item => item.Uid == itemUid)
               ?? Outfit2.Values.FirstOrDefault(item => item.Uid == itemUid)
               ?? Badge.Values.FirstOrDefault(item => item.Uid == itemUid);
    }

    public Item? Get(EquipSlot equipSlot) {
        return Gear.TryGetValue(equipSlot, out Item? item) ? item
            : Outfit.TryGetValue(equipSlot, out item) ? item
            : null;
    }

    public Item? Get(BadgeType badgeType) {
        return Badge.TryGetValue(badgeType, out Item? item) ? item : null;
    }

    /// <summary>
    /// Equips an item to its specified slot
    /// </summary>
    /// <param name="itemUid">The uid of the item to be equipped</param>
    /// <param name="slot">The slot to be equipped to.</param>
    /// <param name="isSkin">Whether the item is a skin or not.</param>
    /// <returns>The items if any that were unequipped to equip this item.</returns>
    public bool Equip(long itemUid, EquipSlot slot, bool isSkin) {
        return Equip(itemUid, slot, isSkin ? EquipKind.Outfit : EquipKind.Gear);
    }

    /// <summary>
    /// Equips an item to a slot. The client's kind (0 gear, 1 outfit, 2 the second outfit tab) is a wish:
    /// the item's own type and the second tab's period pick the tab (EquipKind.Resolve).
    /// </summary>
    /// <param name="closet">A closet equip: KMS2 sends ItemPutOn before the bag remove there (the plain
    /// equip sends the remove first). Kept to an item that displaces nothing, the only case KMS2 shows; a
    /// displaced item needs the bag slot freed first.</param>
    public bool Equip(long itemUid, EquipSlot slot, byte kind, bool closet = false) {
        if (!Enum.IsDefined<EquipSlot>(slot)) {
            return false;
        }
        if (kind > EquipKind.Outfit2) {
            return false;
        }

        lock (session.Item) {
            // Check that item is valid and can be equipped.
            Item? item = session.Item.Inventory.Get(itemUid);
            if (item == null) {
                session.Send(NoticePacket.MessageBox(StringCode.s_item_invalid_do_not_have));
                return false;
            }
            StringCode result = ValidateEquipItem(session, item);
            if (result != StringCode.s_empty_string) {
                session.Send(NoticePacket.MessageBox(result));
                return false;
            }

            // The client names a tab, but the item's own type and the second tab's period decide it.
            Character character = session.Player.Value.Character;
            bool tabActive = session.ServerTableMetadata.FeatureTable.IsOn(EquipKind.Outfit2Feature) && SkinTabPeriod.IsActive(character.SkinTabStart, character.SkinTabEnd, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            bool isSkin = item.Metadata.Property.IsSkin;
            kind = EquipKind.Resolve(kind, isSkin, slot, tabActive) ?? kind;
            if (!ValidEquipSlotForItem(slot, item)) {
                return false;
            }

            ConcurrentDictionary<EquipSlot, Item> equips = Tab(kind);
            // The worn items that come off: those whose slots overlap the new item's. An overall or a two-handed weapon
            // is worn under its first slot only, so pants find the overall by its slots, not by the key PA: the client
            // writes the new item into its own slot (equipment.cpp:2174) and waits for the server's take-off. The new
            // item's bag slot is free for the first of them, each further one needs a free slot; without it the bag
            // is full (the client checks no bag space before it asks).
            List<EquipSlot> displaced = FittingDollRules.Displaced(slot, item.Metadata.SlotNames, Worn(equips, slot));
            if (displaced.Count > session.Item.Inventory.FreeSlots(isSkin ? InventoryType.Outfit : InventoryType.Gear) + 1) {
                session.Send(ItemInventoryPacket.Error(ItemInventoryError.s_err_inventory));
                return false;
            }

            bool wornFirst = closet && displaced.Count == 0;
            // Remove item being equipped from inventory so unequipped items and be moved there.
            if (!session.Item.Inventory.Remove(itemUid, out item, notify: !wornFirst)) {
                return false;
            }

            // The first one goes to the new item's place in the bag.
            short bagSlot = item.Slot;
            foreach (EquipSlot unequipSlot in displaced) {
                if (!UnequipInternal(unequipSlot, kind, bagSlot)) {
                    throw new InvalidOperationException("Failed to unequip item");
                }
                bagSlot = -1;
            }

            if (item.Metadata.Limit.TransferType is TransferType.BindOnEquip or TransferType.BindOnLoot) {
                session.Item.Bind(item);
            }

            item.Group = kind switch {
                EquipKind.Outfit2 => ItemGroup.Outfit2,
                EquipKind.Outfit => ItemGroup.Outfit,
                _ => ItemGroup.Gear,
            };
            item.Slot = (short) slot;
            equips[slot] = item;
            // The client puts an item of type 2 into the second outfit tab; any other item goes by its own kind.
            session.Field?.Broadcast(EquipPacket.EquipItem(session.Player, item, kind == EquipKind.Outfit2 ? EquipKind.Outfit2 : EquipKind.Gear));
            if (wornFirst) {
                session.Send(ItemInventoryPacket.Remove(itemUid));
            }
            if (item.Template != null) {
                session.ConditionUpdate(ConditionType.change_ugc_equip);
            }
            session.Stats.Refresh();
            // equip_exist quests count the worn items (QuestManager.UpdateEquipped).
            session.Quest?.UpdateEquipped();
            return true;
        }
    }

    /// <summary>
    /// Unequips an item.
    /// </summary>
    /// <param name="itemUid">The uid of the item to be unequipped</param>
    /// <returns></returns>
    public bool Unequip(long itemUid) {
        lock (session.Item) {
            // Unequip from Gear.
            foreach ((EquipSlot slot, Item item) in Gear) {
                if (itemUid == item.Uid) {
                    if (UnequipInternal(slot, EquipKind.Gear, takenOff: true)) {
                        session.Stats.Refresh();
                        session.Quest?.UpdateEquipped();
                        return true;
                    }
                }
            }

            // Unequip from Outfit.
            foreach ((EquipSlot slot, Item item) in Outfit) {
                if (itemUid == item.Uid) {
                    if (UnequipInternal(slot, EquipKind.Outfit, takenOff: true)) {
                        session.Stats.Refresh();
                        session.Quest?.UpdateEquipped();
                        return true;
                    }
                }
            }

            // Unequip from the second outfit tab.
            foreach ((EquipSlot slot, Item item) in Outfit2) {
                if (itemUid == item.Uid) {
                    if (UnequipInternal(slot, EquipKind.Outfit2, takenOff: true)) {
                        session.Stats.Refresh();
                        session.Quest?.UpdateEquipped();
                        return true;
                    }
                }
            }

            return false;
        }
    }

    public bool EquipBadge(long itemUid) {
        lock (session.Item) {
            Item? badge = session.Item.Inventory.Get(itemUid);
            if (badge == null) {
                session.Send(NoticePacket.MessageBox(StringCode.s_item_invalid_do_not_have));
                return false;
            }
            StringCode result = ValidateEquipItem(session, badge);
            if (result != StringCode.s_empty_string) {
                session.Send(NoticePacket.MessageBox(result));
                return false;
            }

            // Remove item being equipped from inventory so unequipped items and be moved there.
            if (!session.Item.Inventory.Remove(itemUid, out badge) || badge.Badge == null) {
                return false;
            }

            if (!UnequipBadge(badge.Badge.Type, badge.Slot)) {
                throw new InvalidOperationException("Failed to unequip badge");
            }

            if (badge.Metadata.Limit.TransferType is TransferType.BindOnEquip or TransferType.BindOnLoot) {
                session.Item.Bind(badge);
            }

            badge.Group = ItemGroup.Badge;
            badge.Slot = -1;
            Badge[badge.Badge.Type] = badge;
            session.Field?.Broadcast(EquipPacket.EquipBadge(session.Player, badge));
            session.Stats.Refresh();

            if (badge.Badge.Type == BadgeType.PetSkin) {
                session.Pet?.BadgeChanged(badge.Badge);
            }

            return true;
        }
    }

    /// <summary>
    /// Equips a cosmetic item, unequips an cosmetic item (Hair, Eyes, Face Decor), and discards the previous cosmetic item.
    /// </summary>
    /// <param name="cosmetic">The hair, face, or face decor item to equip.</param>
    /// <param name="equipSlot">Slot to equip the cosmetic item.</param>
    public bool EquipCosmetic(Item cosmetic, EquipSlot equipSlot) {
        if (equipSlot is not (EquipSlot.HR or EquipSlot.FA or EquipSlot.FD)) {
            return false;
        }

        if (!ValidEquipSlotForItem(equipSlot, cosmetic)) {
            return false;
        }

        lock (session.Item) {
            StringCode result = ValidateEquipItem(session, cosmetic);
            if (result != StringCode.s_empty_string) {
                session.Send(NoticePacket.MessageBox(result));
                return false;
            }

            Item? currentCosmetic = Get(equipSlot);
            // Unequip and discard cosmetic item.
            if (currentCosmetic != null && !Unequip(currentCosmetic.Uid)) {
                return false;
            }

            // Item needs to be in the Outfit item group to display.
            cosmetic.Group = ItemGroup.Outfit;
            cosmetic.Slot = (short) equipSlot;
            Outfit[equipSlot] = cosmetic;
            session.Field?.Broadcast(EquipPacket.EquipItem(session.Player, cosmetic, 0));
            session.Quest?.UpdateEquipped();
            return true;
        }
    }

    public bool UnequipBadge(BadgeType slot, short inventorySlot = -1) {
        if (!Enum.IsDefined<BadgeType>(slot)) {
            return false;
        }

        lock (session.Item) {
            if (!Badge.ContainsKey(slot)) {
                return true; // Nothing to unequip
            }

            // Checked before the badge comes off: a full tab used to drop the badge.
            if (session.Item.Inventory.FreeSlots(InventoryType.Badge) == 0) {
                return false;
            }

            if (!Badge.TryRemove(slot, out Item? unequipBadge)) {
                return true;
            }

            if (unequipBadge.Badge == null) {
                throw new InvalidOperationException("Unequipped badge that is not a badge");
            }

            unequipBadge.Group = ItemGroup.Default;
            unequipBadge.Slot = inventorySlot;

            // KMS2 order: the badge leaves its slot (BadgeEquip 1), then the bag add.
            session.Field?.Broadcast(EquipPacket.UnequipBadge(session.Player, unequipBadge.Badge.Type));
            bool success = session.Item.Inventory.Add(unequipBadge, returned: true);
            if (!success) {
                throw new InvalidOperationException($"Failed to unequip badge: {unequipBadge.Uid}");
            }
            session.Stats.Refresh();

            if (unequipBadge.Badge.Type == BadgeType.PetSkin) {
                session.Pet?.BadgeChanged(null);
            }
            return true;
        }
    }

    // The worn items with the slots they take (FittingDollRules.Displaced), the one worn in slot first.
    private static IEnumerable<(EquipSlot, IReadOnlyCollection<EquipSlot>, EquipSlot)> Worn(ConcurrentDictionary<EquipSlot, Item> equips, EquipSlot slot) =>
        equips.OrderBy(entry => entry.Key != slot)
            .Select(entry => (entry.Key, (IReadOnlyCollection<EquipSlot>) entry.Value.Metadata.SlotNames, entry.Key));

    // Takes the worn overalls and two-handed weapons out whose slots another worn item of the tab takes too (pants put
    // on over an overall left both on before Equip looked at the worn item's slots). The single-slot item was put on
    // last, so it stays, as Equip leaves it. The items whose very slot another worn item has (LoadWorn) come with them.
    // Only at load: nothing is sent, the caller puts the items in the bag or the mail (InventoryManager).
    internal List<Item> TakeOverlapping() {
        var taken = new List<Item>(sameSlot);
        sameSlot.Clear();
        foreach (ConcurrentDictionary<EquipSlot, Item> equips in new[] { Gear, Outfit, Outfit2 }) {
            foreach ((EquipSlot slot, Item item) in equips.Where(entry => entry.Value.Metadata.SlotNames.Length > 1).ToList()) {
                bool overlaps = FittingDollRules.Displaced(slot, item.Metadata.SlotNames, Worn(equips, slot)).Any(other => other != slot);
                if (overlaps && equips.TryRemove(slot, out _)) {
                    taken.Add(item);
                }
            }
        }
        return taken;
    }

    private ConcurrentDictionary<EquipSlot, Item> Tab(byte kind) {
        return kind switch {
            EquipKind.Outfit2 => Outfit2,
            EquipKind.Outfit => Outfit,
            _ => Gear,
        };
    }

    // KMS2 order: an item that is taken off is sent as ItemPutOff and then added to the bag; an item that makes
    // room for another is added to the bag first (takenOff false).
    private bool UnequipInternal(EquipSlot slot, byte kind, short inventorySlot = -1, bool takenOff = false) {
        bool isSkin = kind != EquipKind.Gear;
        ConcurrentDictionary<EquipSlot, Item> equips = Tab(kind);
        if (!equips.ContainsKey(slot)) {
            return true; // Nothing to unequip
        }

        // The bag is checked before the item leaves its equip slot: a full bag kept it out of both, so the
        // item was lost. Hair, ears, a face and face decoration are discarded, not put in the bag: a full outfit tab
        // refused a paid beauty change (the hair worn could not come off).
        bool discarded = slot is EquipSlot.HR or EquipSlot.ER or EquipSlot.FA or EquipSlot.FD;
        if (!discarded && session.Item.Inventory.FreeSlots(isSkin ? InventoryType.Outfit : InventoryType.Gear) == 0) {
            return false;
        }
        if (!equips.TryRemove(slot, out Item? unequipItem)) {
            return true;
        }

        unequipItem.Group = ItemGroup.Default;
        unequipItem.Slot = inventorySlot;
        if (takenOff) {
            session.Field?.Broadcast(EquipPacket.UnequipItem(session.Player, unequipItem));
        }

        bool success;
        if (discarded) {
            session.Item.Inventory.Discard(unequipItem);
            success = true;
        } else {
            success = session.Item.Inventory.Add(unequipItem, returned: true);
        }

        if (!success) {
            throw new InvalidOperationException($"Failed to unequip item: {unequipItem.Uid}");
        }

        if (!takenOff) {
            session.Field?.Broadcast(EquipPacket.UnequipItem(session.Player, unequipItem));
        }
        session.Buffs.RemoveItemBuffs(unequipItem);
        return true;
    }

    /// <summary>
    /// Swaps a worn hand item with the item in the other hand (ItemEquip mode 2).
    /// </summary>
    public bool SwapHands(long itemUid, EquipSlot target) {
        lock (session.Item) {
            foreach (byte kind in new[] { EquipKind.Gear, EquipKind.Outfit, EquipKind.Outfit2 }) {
                ConcurrentDictionary<EquipSlot, Item> equips = Tab(kind);
                foreach ((EquipSlot from, Item item) in equips) {
                    if (item.Uid != itemUid) {
                        continue;
                    }

                    equips.TryGetValue(target, out Item? other);
                    if (other == null || !EquipKind.CanSwapHands(from, target, item.Type, other.Type)) {
                        return false;
                    }

                    session.Field?.Broadcast(EquipPacket.UnequipItem(session.Player, item));
                    session.Field?.Broadcast(EquipPacket.UnequipItem(session.Player, other));
                    item.Slot = (short) target;
                    other.Slot = (short) from;
                    equips[target] = item;
                    equips[from] = other;
                    byte type = kind == EquipKind.Outfit2 ? EquipKind.Outfit2 : EquipKind.Gear;
                    session.Field?.Broadcast(EquipPacket.EquipItem(session.Player, item, type));
                    session.Field?.Broadcast(EquipPacket.EquipItem(session.Player, other, type));
                    session.Stats.Refresh();
                    return true;
                }
            }

            return false;
        }
    }

    // The client's checks before it sends an equip (Unk_Inventory::RequestEquipItem, inventory.cpp:1242, through
    // GetItemUseError and GetItemRequirementError, :1578-1601), in its order: an expired item (a maid furnishing
    // excepted; the shared expiry check also excepts a pet, item type 11, which has no equip slot), a PC bang item
    // away from a PC bang, the gender (CItemData::IsGenderAllowed: 2 is either, notice s_err_gender), the job
    // (ItemLimit::IsJobAllowed: a job in disableJobLimit is refused, a beginner counts as a knight, a list naming
    // job 0 or the beginner allows all), the level, a premium-club item without premium club, a wedding item unless
    // married (also with a divorce filed, WeddingManager::IsInProgress). The premium-club and wedding refusals are
    // by-key strings with no code to send, so a packet the client would not send gets s_item_err_puton for them. A
    // binding to another character is the server's own check, last. The client's badge equip (EquipGem,
    // gemslot_2.cpp:441) runs none of these; the server runs them on badges too (KR: the 566 badges have no gender,
    // premium-club or wedding limit).
    public static StringCode ValidateEquipItem(GameSession session, Item item) {
        Character character = session.Player.Value.Character;
        ItemMetadataLimit limit = item.Metadata.Limit;
        if (!ItemLockRules.ExpiryAllowsUse(item.IsExpired(), item.Metadata.Property.Type, MaidRules.MaidId(item.Metadata, false))) {
            return StringCode.s_item_err_puton_expired;
        }
        if (limit.RequirePcBang && session.PcBang.Grade <= 0) {
            return StringCode.s_item_err_puton_pcbang;
        }
        if (limit.Gender != Gender.All && limit.Gender != character.Gender) {
            return StringCode.s_err_gender;
        }
        if (!ItemUseHandler.JobAllowed(limit, character.Job.Code())) {
            return StringCode.s_item_err_puton_job;
        }
        if (limit.Level > character.Level) {
            return StringCode.s_item_err_puton_low_level;
        }
        if (limit.RequireVip && session.Player.Value.Account.PremiumTime <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) {
            return StringCode.s_item_err_puton;
        }
        if (limit.RequireWedding && !MarriageManager.InProgress(session.Marriage.Marriage.Status)) {
            return StringCode.s_item_err_puton;
        }
        if (item.Transfer?.Binding != null && item.Transfer.Binding.CharacterId != session.CharacterId) {
            return StringCode.s_item_err_puton_invalid_binding;
        }
        // A gem bound to another character keeps the item off too (invenslot.cpp:2116, FUN_1406343b0's
        // AllGemsUsableByCharacter).
        if (FittingDollRules.BoundOtherOwner(item, session.CharacterId) != 0) {
            return StringCode.s_item_err_puton_invalid_binding;
        }

        return StringCode.s_empty_string;
    }

    private static bool ValidEquipSlot(EquipSlot slot) {
        return slot is not (EquipSlot.SK or EquipSlot.OH or EquipSlot.ER or EquipSlot.Unknown);
    }

    private static bool ValidEquipSlotForItem(EquipSlot slot, Item item) {
        if (!ValidEquipSlot(slot) || item.Metadata.SlotNames.Length == 0) {
            return false;
        }

        // LH and RH are both valid for OH equip.
        if (item.Metadata.SlotNames.Contains(EquipSlot.OH)) {
            return slot is EquipSlot.LH or EquipSlot.RH;
        }

        return slot == item.Metadata.SlotNames[0];
    }

    public void Save(GameStorage.Request db) {
        lock (session.Item) {
            db.SaveItems(0, delete.ToArray());
            db.SaveItems(session.CharacterId, Gear.Values.ToArray());
            db.SaveItems(session.CharacterId, Outfit.Values.ToArray());
            db.SaveItems(session.CharacterId, Outfit2.Values.ToArray());
            db.SaveItems(session.CharacterId, Badge.Values.ToArray());
        }
    }
}
