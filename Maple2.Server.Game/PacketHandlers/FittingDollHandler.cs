using System.Collections.Concurrent;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets.Helper;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.PacketHandlers;

// FittingDoll 0x0042, the home mannequin window. Only the owner of the mannequin's plot dresses it
// (s_fittingdoll_error_invalid_owner); results go to the field as FittingDoll 0x7B modes 6 and 7, refusals to the
// sender as mode 0xb.
public class FittingDollHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.FittingDoll;

    private enum Command : byte {
        PutOn = 2, // InvenSlot::FUN_141405a60 (invenslot.cpp:675): i64 doll uid, i64 item uid, u8 slot
        Transform = 3, // UIFittingDollDialog (uifittingdolldialog.cpp:180): i64 doll uid
        PutOff = 7, // fittingdollslot_2.cpp:369: i64 doll uid, u8 slot
        Destroy = 9, // networkservice.cpp:520, uimessagebox.cpp:1433 and mypc.cpp:4095: i64 doll uid, i64 item uid
        ReturnAll = 10, // mypc.cpp:4118, before the doll is recalled: i64 doll uid
    }

    public override void Handle(GameSession session, IByteReader packet) {
        var command = (Command) packet.ReadByte();
        long dollUid = packet.ReadLong();
        switch (command) {
            case Command.PutOn:
                long itemUid = packet.ReadLong();
                EquipSlot slot = packet.ReadSlot();
                Send(session, PutOn(session, dollUid, itemUid, slot));
                return;
            case Command.Transform:
                Send(session, Transform(session, dollUid));
                return;
            case Command.PutOff:
                Send(session, PutOff(session, dollUid, packet.ReadSlot()));
                return;
            case Command.Destroy:
                Send(session, Destroy(session, dollUid, packet.ReadLong()));
                return;
            case Command.ReturnAll:
                FieldFittingDoll? doll = session.Field?.GetFittingDoll(dollUid);
                if (doll == null) {
                    Send(session, FittingDollRules.Error.InvalidDoll);
                } else if (doll.Plot.OwnerId != session.AccountId) {
                    Send(session, FittingDollRules.Error.InvalidOwner);
                } else {
                    ReturnItems(session, dollUid);
                }
                return;
            default:
                Logger.Debug("FittingDoll {Command} for doll {DollUid} not handled", command, dollUid);
                return;
        }
    }

    private static void Send(GameSession session, FittingDollRules.Error error) {
        if (error != FittingDollRules.Error.None) {
            session.Send(FittingDollPacket.Error(error));
        }
    }

    private static FittingDollRules.Error PutOn(GameSession session, long dollUid, long itemUid, EquipSlot slot) {
        FieldFittingDoll? doll = session.Field?.GetFittingDoll(dollUid);
        if (doll == null) {
            return FittingDollRules.Error.InvalidDoll;
        }
        if (doll.Plot.OwnerId != session.AccountId) {
            return FittingDollRules.Error.InvalidOwner;
        }

        lock (session.Item) {
            lock (doll.Lock) {
                if (doll.Removed) {
                    return FittingDollRules.Error.InvalidDoll;
                }
                Reload(session, doll);
                Item? item = session.Item.Inventory.Get(itemUid);
                if (item == null || (item.ExpiryTime > 0 && item.ExpiryTime <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())) {
                    return FittingDollRules.Error.InvalidItem;
                }
                if (!FittingDollRules.SlotFits(slot, item.Metadata.SlotNames)) {
                    return FittingDollRules.Error.InvalidSlot;
                }
                FittingDollRules.Error error = FittingDollRules.CanWear(doll.Data, item.Metadata.Property.IsSkin,
                    item.Metadata.Limit.Gender, FittingDollRules.BoundToOther(item.Transfer?.Binding, session.CharacterId));
                if (error != FittingDollRules.Error.None) {
                    return error;
                }

                // The items taken off go to the inventory; the item put on frees its own slot there.
                List<Item> displaced = FittingDollRules.Displaced(slot, item.Metadata.SlotNames, doll.Worn());
                foreach (IGrouping<InventoryType, Item> group in displaced.GroupBy(worn => worn.Inventory)) {
                    int free = session.Item.Inventory.FreeSlots(group.Key) + (group.Key == item.Inventory ? 1 : 0);
                    if (group.Count() > free) {
                        return FittingDollRules.Error.InventoryFull;
                    }
                }

                if (!session.Item.Inventory.Remove(itemUid, out item)) {
                    return FittingDollRules.Error.InvalidItem;
                }
                short inventorySlot = item.Slot;
                item.Group = ItemGroup.FittingDoll;
                item.Slot = (short) slot;
                // The items taken off that become this character's move in the put-on's own write (SwapFittingDoll):
                // each moved in a write of its own after it, a crash in between left a taken-off item on the doll's
                // slot beside the one put on. An item bound to another character of the account goes to that
                // character afterwards, as before (ToInventoryOrMail), and so does one holding a gem bound to another
                // character (FUN_1406343b0, itemsocketsystemutil.cpp:2534).
                var toCharacter = displaced.Where(worn => FittingDollRules.BoundOtherOwner(worn, session.CharacterId) == 0).ToList();
                var wornSlots = displaced.ToDictionary(worn => worn.Uid, worn => (EquipSlot) worn.Slot);
                foreach (Item worn in toCharacter) {
                    worn.Group = ItemGroup.Default;
                    worn.Slot = -1;
                }
                ItemMove moved;
                using (GameStorage.Request db = session.GameStorage.Context()) {
                    moved = toCharacter.Count == 0
                        ? db.PutOnFittingDoll(item, doll.Uid, doll.Plot.Id)
                        : db.SwapFittingDoll(doll.Uid, doll.Plot.Id, session.CharacterId, [item], toCharacter);
                }
                if (moved != ItemMove.Moved) {
                    // Nothing was written: the item goes back where it was and the doll is unchanged. TargetGone is a
                    // doll whose cube was removed (and saved) in another field instance of this home; SourceGone a
                    // taken-off item another field instance of this home already took.
                    foreach (Item worn in toCharacter) {
                        worn.Group = ItemGroup.FittingDoll;
                        worn.Slot = (short) wornSlots[worn.Uid];
                    }
                    item.Group = ItemGroup.Default;
                    item.Slot = inventorySlot;
                    if (!session.Item.AddOrMail(item, returned: true)) {
                        Serilog.Log.Logger.Error("Failed to put item {ItemUid} back after a failed fitting doll save", item.Uid);
                    }
                    if (moved == ItemMove.SourceGone) {
                        Reload(session, doll);
                    }
                    return moved == ItemMove.TargetGone ? FittingDollRules.Error.InvalidDoll : FittingDollRules.Error.InvalidItem;
                }

                foreach (Item worn in displaced) {
                    EquipSlot wornSlot = wornSlots[worn.Uid];
                    doll.Items.Remove(wornSlot);
                    session.Field?.Broadcast(FittingDollPacket.PutOff(doll, wornSlot));
                    if (toCharacter.Contains(worn)) {
                        ToInventoryStored(session, worn);
                    } else {
                        ToInventoryOrMail(session, doll.Uid, worn);
                    }
                }
                doll.Items[slot] = item;
                session.Field?.Broadcast(FittingDollPacket.PutOn(doll, item));
                return FittingDollRules.Error.None;
            }
        }
    }

    // Swaps the doll's items with the character's worn items of the doll's kind (gear or outfit). The client tests
    // the same before it asks (UIFittingDollDialog::CanWearEquipment): every doll item must be one the character may
    // wear, and every worn item one the doll may. The swap is one save: on any failure nothing moves, in memory or
    // in the DB, and the sender gets s_fittingdoll_failswap.
    private static FittingDollRules.Error Transform(GameSession session, long dollUid) {
        FieldFittingDoll? doll = session.Field?.GetFittingDoll(dollUid);
        if (doll == null) {
            return FittingDollRules.Error.InvalidDoll;
        }
        if (doll.Plot.OwnerId != session.AccountId) {
            return FittingDollRules.Error.InvalidOwner;
        }

        lock (session.Item) {
            lock (doll.Lock) {
                if (doll.Removed) {
                    return FittingDollRules.Error.InvalidDoll;
                }
                Reload(session, doll);
                bool outfit = doll.Data.Type != 0;
                ConcurrentDictionary<EquipSlot, Item> equips = outfit ? session.Item.Equips.Outfit : session.Item.Equips.Gear;

                var dollSide = new List<FittingDollRules.SwapEntry<Item>>();
                foreach ((EquipSlot slot, Item item) in doll.Items) {
                    bool moves = !FittingDollRules.BodyPart(item.Metadata.SlotNames);
                    if (moves) {
                        FittingDollRules.Error error = CanWearFromDoll(session, item);
                        if (error != FittingDollRules.Error.None) {
                            return error;
                        }
                    }
                    dollSide.Add(new(item, slot, item.Metadata.SlotNames, moves));
                }
                var characterSide = new List<FittingDollRules.SwapEntry<Item>>();
                foreach ((EquipSlot slot, Item item) in equips) {
                    ItemMetadataProperty property = item.Metadata.Property;
                    bool moves = FittingDollRules.Swaps(doll.Data, property.IsSkin, property.SubType, item.Metadata.SlotNames);
                    if (moves) {
                        FittingDollRules.Error error = FittingDollRules.CanWear(doll.Data, property.IsSkin, item.Metadata.Limit.Gender);
                        if (error != FittingDollRules.Error.None) {
                            return error;
                        }
                    }
                    characterSide.Add(new(item, slot, item.Metadata.SlotNames, moves));
                }

                (List<Item> toCharacter, List<Item> toDoll, bool partial) = FittingDollRules.Swap(dollSide, characterSide);
                if (toCharacter.Count == 0 && toDoll.Count == 0) {
                    session.Send(FittingDollPacket.Transform(doll, FittingDollRules.TransformResult.Nothing));
                    return FittingDollRules.Error.None;
                }

                // Changed only here, so a failed save can put each item back as it was.
                var before = toCharacter.Concat(toDoll).Select(item => (item, item.Group, item.Slot, item.Transfer?.Clone())).ToList();
                var dollSlots = toCharacter.ToDictionary(item => item.Uid, item => (EquipSlot) item.Slot);
                var bound = new List<Item>();
                Character character = session.Player.Value.Character;
                foreach (Item item in toCharacter) {
                    // Wearing binds, as an equip does (EquipManager.Equip).
                    if ((item.Metadata.Limit.TransferType is TransferType.BindOnEquip or TransferType.BindOnLoot) && item.Transfer?.Bind(character) == true) {
                        bound.Add(item);
                    }
                    item.Group = outfit ? ItemGroup.Outfit : ItemGroup.Gear;
                    item.Slot = (short) FittingDollRules.WornSlot((EquipSlot) item.Slot, item.Metadata.SlotNames);
                }
                foreach (Item item in toDoll) {
                    item.Group = ItemGroup.FittingDoll;
                }

                ItemMove moved;
                using (GameStorage.Request db = session.GameStorage.Context()) {
                    moved = db.SwapFittingDoll(doll.Uid, doll.Plot.Id, session.CharacterId, toDoll, toCharacter);
                }
                if (moved != ItemMove.Moved) {
                    foreach ((Item item, ItemGroup group, short slot, ItemTransfer? transfer) in before) {
                        item.Group = group;
                        item.Slot = slot;
                        item.Transfer = transfer;
                    }
                    if (moved == ItemMove.TargetGone) {
                        return FittingDollRules.Error.InvalidDoll;
                    }
                    if (moved == ItemMove.SourceGone) {
                        Reload(session, doll); // the doll was changed in another field instance of this home
                    }
                    return FittingDollRules.Error.FailSwap;
                }

                foreach (Item item in toDoll) {
                    equips.TryRemove((EquipSlot) item.Slot, out _);
                    session.Field?.Broadcast(EquipPacket.UnequipItem(session.Player, item));
                    session.Buffs.RemoveItemBuffs(item);
                }
                foreach (Item item in toCharacter) {
                    doll.Items.Remove(dollSlots[item.Uid]);
                    session.Field?.Broadcast(FittingDollPacket.PutOff(doll, dollSlots[item.Uid]));
                }
                foreach (Item item in toCharacter) {
                    equips[(EquipSlot) item.Slot] = item;
                    session.Field?.Broadcast(EquipPacket.EquipItem(session.Player, item, EquipKind.Gear));
                }
                foreach (Item item in bound) {
                    session.Send(ItemBindPacket.For(item, inBag: false));
                }
                foreach (Item item in toDoll) {
                    doll.Items[(EquipSlot) item.Slot] = item;
                    session.Field?.Broadcast(FittingDollPacket.PutOn(doll, item));
                }
                if (toCharacter.Any(item => item.Template != null)) {
                    session.ConditionUpdate(ConditionType.change_ugc_equip);
                }
                session.Stats.Refresh();
                session.Quest?.UpdateEquipped();
                session.Send(FittingDollPacket.Transform(doll, partial ? FittingDollRules.TransformResult.Partial : FittingDollRules.TransformResult.Done));
                return FittingDollRules.Error.None;
            }
        }
    }

    // A doll item the character is to wear (FittingDollPC::FUN_14121c870): one bound to another character, or holding
    // a gem bound to another character (FUN_1406343b0, itemsocketsystemutil.cpp:2534), is refused as in a put; one the character may not use (Unk_Inventory::GetItemUseError: expired, gender, job,
    // level) is s_fittingdoll_Invaliditem_limit.
    private static FittingDollRules.Error CanWearFromDoll(GameSession session, Item item) {
        if (FittingDollRules.BoundOtherOwner(item, session.CharacterId) != 0) {
            return FittingDollRules.Error.InvalidBinding;
        }
        if (EquipManager.ValidateEquipItem(session, item) != StringCode.s_empty_string) {
            return FittingDollRules.Error.ItemLimit;
        }
        return FittingDollRules.Error.None;
    }

    private static FittingDollRules.Error PutOff(GameSession session, long dollUid, EquipSlot slot) {
        FieldFittingDoll? doll = session.Field?.GetFittingDoll(dollUid);
        if (doll == null) {
            return FittingDollRules.Error.InvalidDoll;
        }
        if (doll.Plot.OwnerId != session.AccountId) {
            return FittingDollRules.Error.InvalidOwner;
        }

        lock (session.Item) {
            lock (doll.Lock) {
                if (doll.Removed) {
                    return FittingDollRules.Error.InvalidDoll;
                }
                Reload(session, doll);
                if (!doll.Items.TryGetValue(slot, out Item? item)) {
                    return FittingDollRules.Error.InvalidItem;
                }
                // Another character of the account may not take an item bound to the character that put it on, nor
                // one with an unlocked gem bound to another character: while FittingDollEquipAll (0xd4) is on the
                // client takes off neither (FUN_140a66200, inventory.cpp:1661, through FittingDollRules.BindingOwner;
                // FittingDollSlot::DestroyDollItem, fittingdollslot_2.cpp:325). It lets a gemless skin through only
                // while a TransferItemBound game event sets CGameRule::m_transferItemBound; the server does the same,
                // and the skin takes the binding of the character it moves to (EventSaleRules.TransfersBound). While
                // 0xd4 is off the client tests nothing; the server still refuses, so a bound item never moves to
                // another character by a take-off outside the event.
                bool transfer = false;
                if (FittingDollRules.BindingOwner(item, session.CharacterId).CharacterId != 0) {
                    if (!EventSaleRules.TransfersBound(session.FindEvent(GameEventType.TransferItemBound), item)) {
                        return FittingDollRules.Error.InvalidBinding;
                    }
                    transfer = true;
                }
                // The client refuses a take-off into a full inventory the same way (FittingDollPC::FUN_14121c9d0).
                if (session.Item.Inventory.FreeSlots(item.Inventory) <= 0) {
                    return FittingDollRules.Error.InventoryFull;
                }

                ItemBinding? binding = item.Transfer?.Binding;
                doll.Items.Remove(slot);
                if (transfer) {
                    item.Transfer?.Rebind(session.Player.Value.Character);
                }
                session.Field?.Broadcast(FittingDollPacket.PutOff(doll, slot));
                if (!ToInventoryOrMail(session, doll.Uid, item)) {
                    // The move was not written (it failed, or another instance of this home took the row): the item
                    // keeps its binding, group and slot, and the doll shows its stored rows again. Before, the item
                    // stayed rebound and off the doll in memory while its row was still on the cube.
                    if (binding != null) {
                        item.Transfer?.RestoreBinding(binding);
                    }
                    item.Group = ItemGroup.FittingDoll;
                    item.Slot = (short) slot;
                    Reload(session, doll);
                    return FittingDollRules.Error.InvalidItem;
                }
                return FittingDollRules.Error.None;
            }
        }
    }

    // Destroys a doll item bound to a character outside the plot owner's account, which no recall can give back to
    // anyone the owner plays. The client asks only for such an item (Unk_Inventory::FUN_140a66200, inventory.cpp:1661,
    // reasons 4 and 5: the character of the item's binding, or of a gem's (FittingDollRules.BindingOwner), is not in
    // the account's character list): after the owner confirms
    // s_strDestroyDollItem on a take-off (uimessagebox.cpp:1433), and for each such item before a recall (mypc.cpp:4095,
    // then mode 10). While FittingDollEquipAll (0xd4, on in KR) is off the request is dropped. The row is deleted only while it is still
    // on the cube; the field then gets the take-off (0x7B mode 7), as the client has no other answer for it.
    private FittingDollRules.Error Destroy(GameSession session, long dollUid, long itemUid) {
        if (!session.ServerTableMetadata.FeatureTable.IsOn(FittingDollRules.EquipAllFeature)) {
            return FittingDollRules.Error.None;
        }
        FieldFittingDoll? doll = session.Field?.GetFittingDoll(dollUid);
        if (doll == null) {
            return FittingDollRules.Error.InvalidDoll;
        }
        if (doll.Plot.OwnerId != session.AccountId) {
            return FittingDollRules.Error.InvalidOwner;
        }

        lock (session.Item) {
            lock (doll.Lock) {
                if (doll.Removed) {
                    return FittingDollRules.Error.InvalidDoll;
                }
                Reload(session, doll);
                (EquipSlot slot, Item? item) = doll.Items.FirstOrDefault(entry => entry.Value.Uid == itemUid);
                if (item == null) {
                    return FittingDollRules.Error.InvalidItem;
                }
                (long bound, bool gem) = FittingDollRules.BindingOwner(item, session.CharacterId);
                if (bound == 0) {
                    // Nothing binds it to someone else: taken off as any item.
                    return item.Transfer?.Binding is { CharacterId: not 0 } ? FittingDollRules.Error.InvalidBinding : FittingDollRules.Error.InvalidItem;
                }
                using (GameStorage.Request db = session.GameStorage.Context()) {
                    // A character of the account gets the item back with a take-off or a recall. A character that
                    // no longer exists is outside the account.
                    if (db.GetCharacterAccounts([bound]).TryGetValue(bound, out long accountId) && accountId == session.AccountId) {
                        return FittingDollRules.Error.InvalidBinding;
                    }
                    if (!db.DeleteFittingDollItem(item.Uid, doll.Uid)) {
                        Reload(session, doll); // taken off by the same home on another channel
                        return FittingDollRules.Error.InvalidItem;
                    }
                }

                Logger.Information("Account {AccountId} destroyed fitting doll {DollUid} item {ItemId} uid {ItemUid} bound to character {CharacterId} ({Binding})",
                    session.AccountId, doll.Uid, item.Id, item.Uid, bound, gem ? "gem" : "item");
                doll.Items.Remove(slot);
                session.Field?.Broadcast(FittingDollPacket.PutOff(doll, slot));
                return FittingDollRules.Error.None;
            }
        }
    }

    // Gives the owner back every item on the doll with this cube uid: to the inventory, or by mail when it is full
    // or the owner is not in a field. Used before a recall (mode 10); a cube that goes back to storage takes its
    // items off in its own transaction (OwnerOf, Give).
    public static void ReturnItems(GameSession owner, long cubeUid) {
        FieldFittingDoll? doll = owner.Field?.GetFittingDoll(cubeUid);
        lock (owner.Item) {
            lock (doll?.Lock ?? new object()) {
                List<Item> items = Rows(owner, cubeUid);
                if (doll != null) {
                    foreach (EquipSlot slot in doll.Items.Keys.ToList()) {
                        doll.Items.Remove(slot);
                        owner.Field?.Broadcast(FittingDollPacket.PutOff(doll, slot));
                    }
                }
                foreach (Item item in items) {
                    ToInventoryOrMail(owner, cubeUid, item);
                }
            }
        }
    }

    // The character a doll item goes to when it leaves the doll of owner's home.
    // A recall or a removed cube gives an item bound to another character of the account back to that character:
    // the row becomes its own, in its inventory at its next login (an inventory save never deletes rows it does
    // not hold). An item holding a gem bound to another character goes to that character the same way.
    public static long OwnerOf(GameSession owner, Item item) {
        long other = FittingDollRules.BoundOtherOwner(item, owner.CharacterId);
        return other != 0 ? other : owner.CharacterId;
    }

    // The doll items whose rows are stored as their owners' (OwnerOf): owner's own go to the inventory or by mail.
    public static void Give(GameSession owner, IEnumerable<Item> stored) {
        foreach (Item item in stored) {
            if (OwnerOf(owner, item) == owner.CharacterId) {
                ToInventoryStored(owner, item);
            }
        }
    }

    private static List<Item> Rows(GameSession session, long cubeUid) {
        using GameStorage.Request db = session.GameStorage.Context();
        return db.GetItemGroups(cubeUid, ItemGroup.FittingDoll).TryGetValue(ItemGroup.FittingDoll, out List<Item>? held) ? held : [];
    }

    // The DB rows are the authority: the same home open on another channel may have changed them. Entries that left
    // the cube are dropped, and new or changed ones shown, before the doll is changed here.
    private static void Reload(GameSession session, FieldFittingDoll doll) {
        var rows = new Dictionary<EquipSlot, Item>();
        foreach (Item row in Rows(session, doll.Uid)) {
            rows[(EquipSlot) row.Slot] = row;
        }
        foreach ((EquipSlot slot, Item held) in doll.Items.ToList()) {
            if (!rows.TryGetValue(slot, out Item? row) || row.Uid != held.Uid) {
                doll.Items.Remove(slot);
                session.Field?.Broadcast(FittingDollPacket.PutOff(doll, slot));
            }
        }
        foreach ((EquipSlot slot, Item row) in rows) {
            bool shown = doll.Items.ContainsKey(slot);
            doll.Items[slot] = row;
            if (!shown) {
                session.Field?.Broadcast(FittingDollPacket.PutOn(doll, row));
            }
        }
    }

    // Moves the row off the doll to the owner, only while it is still on this cube; false when another instance of
    // the field already took it (the memory entry was stale and nothing is given).
    private static bool ToInventoryOrMail(GameSession owner, long cubeUid, Item item) {
        item.Group = ItemGroup.Default;
        item.Slot = -1;
        using (GameStorage.Request db = owner.GameStorage.Context()) {
            if (!db.MoveItem(item, cubeUid, ItemGroup.FittingDoll, OwnerOf(owner, item))) {
                return false;
            }
        }
        Give(owner, [item]);
        return true;
    }

    // A doll item whose row is the owner's already (group Default) goes to the inventory, or by mail when it has no room.
    private static void ToInventoryStored(GameSession owner, Item item) {
        if (owner.Field != null && owner.Item.Inventory.FreeSlots(item.Inventory) > 0 && owner.Item.Inventory.Add(item, commit: true, returned: true)) {
            return;
        }
        if (!owner.Item.MailHeldItem(item, returned: true)) {
            // The row is the character's now (group Default), so it is in the inventory at the next login.
            Serilog.Log.Logger.Error("Failed to return fitting doll item {ItemUid} to {CharacterId}", item.Uid, owner.CharacterId);
        }
    }
}
