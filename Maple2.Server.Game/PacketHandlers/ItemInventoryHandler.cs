using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Session;
using Maple2.Tools;

namespace Maple2.Server.Game.PacketHandlers;

public class ItemInventoryHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.RequestItemInventory;

    private enum Command : byte {
        Move = 3,
        Drop = 4,
        DropAll = 5,
        // KMS 2525 client: UIInventoryDialog::SendRequestItemInventory (8, tab, flag) and
        // Unk_Inventory::SendRequestItemInventory (9, tab) for the expand button.
        Sort = 8,
        Expand = 9,
    }

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        if (ClientVersion.IsGms2 && command > Command.DropAll) {
            // The global client sends 10 and 11, and nothing between: 6 and 7 are not a drop.
            command = (byte) command is 10 or 11 ? command - 2 : 0;
        }
        switch (command) {
            case Command.Move:
                HandleMove(session, packet);
                return;
            case Command.Drop:
                HandleDrop(session, packet);
                return;
            case Command.DropAll:
                HandleDropAll(session, packet);
                return;
            case Command.Sort:
                HandleSort(session, packet);
                return;
            case Command.Expand:
                HandleExpand(session, packet);
                return;
        }
    }

    private void HandleMove(GameSession session, IByteReader packet) {
        long uid = packet.ReadLong();
        short dstSlot = packet.ReadShort();

        session.Item.Inventory.Move(uid, dstSlot);
    }

    private void HandleDrop(GameSession session, IByteReader packet) {
        if (session.Field == null) {
            return;
        }

        long uid = packet.ReadLong();
        int amount = packet.ReadInt();
        // The client sends 1 to the stack's count; 0 and below fell through to the whole stack.
        if (amount <= 0) {
            return;
        }
        DropItem(session, uid, amount);
    }

    private void HandleDropAll(GameSession session, IByteReader packet) {
        if (session.Field == null) {
            return;
        }

        long uid = packet.ReadLong();
        DropItem(session, uid);
    }

    private void HandleSort(GameSession session, IByteReader packet) {
        byte tab = packet.ReadByte();
        // The client asks this in a confirm box it shows only when the tab holds expired items
        // (UIInventoryDialog::OnClickSort counts IsExpired items, OnSortConfirm sends the answer), so it asks to
        // remove the expired items. The client has no choice for merging, so a sort always merges stacks.
        // The counting helper at 0x14199d840 is named CountStackableItems in the decompiled client, but its body
        // counts CItem::IsExpired; with no expired item the client skips the box and sends false.
        bool removeExpired = packet.ReadBool();
        if (!InventoryTab.TryFromClient(tab, out InventoryType type)) {
            return;
        }

        session.Item.Inventory.Sort(type, removeExpired: removeExpired, mergeStacks: true);
    }

    private void HandleExpand(GameSession session, IByteReader packet) {
        if (!InventoryTab.TryFromClient(packet.ReadByte(), out InventoryType type)) {
            return;
        }

        session.Item.Inventory.Expand(type);
    }

    /// <summary>
    /// Drop (mode 4) and destroy (mode 5). The client sends mode 4 with the count it chose only for an item it may
    /// drop (CItemTransfer::CanDestroy: trade bit, no binding, not locked; no gem; InvenSlot::vfunc_26), and mode 5
    /// from the destroy box it shows for every other item (UIMessageBox::HandleDestroyItemButton).
    /// </summary>
    /// <param name="amount">The amount to drop; -1 destroys the whole item.</param>
    private void DropItem(GameSession session, long uid, int amount = -1) {
        if (session.Field is null) return;
        Item? drop = session.Item.Inventory.Get(uid);
        if (drop == null) {
            return;
        }

        // The client refuses these itself and sends nothing.
        if (!ItemLockRules.CanDrop(session.Player.IsDead,
                ItemLockRules.IsUsable(drop.IsLocked, drop.UnlockTime, DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                uid, session.SummonedPetUid, session.Instrument?.Score?.Uid ?? 0)) {
            return;
        }
        // Nor an item with a gemstone in one of its sockets (CItemSocket FUN_140622750; the client shows
        // s_itembreak_usedgemstone_item and sends nothing).
        if (drop.Socket?.Sockets.Any(gem => gem != null && gem.ItemId != 0) == true) {
            return;
        }

        // A pet whose bag holds items: the client sends the request and shows the server's error 31
        // (s_err_cannot_destroy_petitem_hasitem); the bag's rows would be left with no pet.
        if (InventoryManager.PetBagHasItems(drop)) {
            session.Send(ItemInventoryPacket.Error(ItemInventoryError.s_err_cannot_destroy_petitem_hasitem));
            return;
        }

        if (drop.Metadata.Property.DisableDrop) {
            session.Send(NoticePacket.Notice(NoticePacket.Flags.MessageBox, StringCode.s_item_err_drop));
            return;
        }

        // Mode 4 sends the count chosen in the client, also for an item that does not land (an expired one: the
        // client's CanDestroy has no expiry test); only that count is destroyed, not the whole stack.
        bool toField = amount > 0 && IsFieldDrop(drop);
        // Nothing leaves a room without rewards: no item is put down for another player there (one destroyed is gone).
        if (toField && session.Field.NoRewards) {
            session.Send(NoticePacket.Notice(NoticePacket.Flags.MessageBox, StringCode.s_item_err_drop));
            return;
        }
        if (!session.Item.Inventory.Remove(uid, out drop, amount)) {
            return;
        }

        if (!toField) {
            session.Item.Inventory.Discard(drop);
            return;
        }

        // The row leaves the character before another player can take the item: one that is not written stays in the bag.
        // A part of a stack has a row of its own that nobody owns since the split (Inventory.Remove). Written again here, a
        // refusal put the part back into the bag in memory alone, and a stop before the next save lost it.
        if (drop.Uid == uid) {
            using GameStorage.Request db = session.GameStorage.Context();
            if (!db.SaveItems(0, drop)) {
                session.Item.TakeBackIn(drop);
                session.Send(NoticePacket.Notice(NoticePacket.Flags.MessageBox, StringCode.s_item_err_drop));
                return;
            }
        }
        session.Field.DropItem(session.Player, drop);
    }

    // The item lands on the field (CItemTransfer::CanDestroy: not bound, the trade bit); anything else is destroyed.
    // The client asks only the rule bits, never the item's transfer type or trade rarity, so a black-market-only
    // item (sent with the trade bit, as KMS2 sends it) lands too. The global client's CanDestroy asks the split bit (2)
    // in place of the trade bit.
    internal static bool IsFieldDrop(Item item) {
        TransferFlag bit = ClientVersion.IsGms2 ? TransferFlag.Split : TransferFlag.Trade;
        return item.Transfer != null && !item.IsExpired() && item.Transfer.Flag.HasFlag(bit)
               && item.Transfer.Binding == null;
    }
}
