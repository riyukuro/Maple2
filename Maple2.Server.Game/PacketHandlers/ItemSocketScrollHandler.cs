using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using static Maple2.Model.Error.ItemSocketScrollError;

namespace Maple2.Server.Game.PacketHandlers;

public class ItemSocketScrollHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.ItemSocketScroll;

    private enum Command : byte {
        Unlock = 1,
    }

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required TableMetadataStorage TableMetadata { private get; init; }
    // ReSharper restore All
    #endregion

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.Unlock:
                HandleUnlock(session, packet);
                return;
        }
    }

    private void HandleUnlock(GameSession session, IByteReader packet) {
        long itemUid = packet.ReadLong();
        long scrollUid = packet.ReadLong();

        Item? item;
        ItemSocketScrollMetadata? metadata;
        lock (session.Item) {
            item = session.Item.Inventory.Get(itemUid);
            if (item == null) {
                session.Send(ItemSocketScrollPacket.Error(s_itemsocket_scroll_error_invalid_target));
                return;
            }

            Item? scroll = session.Item.Inventory.Get(scrollUid);
            if (scroll?.Metadata.Function?.Type != ItemFunction.ItemSocketScroll || !int.TryParse(scroll.Metadata.Function.Parameters, out int scrollId)) {
                session.Send(ItemSocketScrollPacket.Error(s_itemsocket_scroll_error_invalid_scroll));
                return;
            }
            // The bag refuses the use of an expired scroll; this is one that ran out while the dialog was open.
            if (scroll.IsExpired()) {
                session.Send(ItemSocketScrollPacket.Error(s_itemsocket_scroll_error_invalid_scroll));
                return;
            }
            if (!TableMetadata.ItemSocketScrollTable.Entries.TryGetValue(scrollId, out metadata)) {
                session.Send(ItemSocketScrollPacket.Error(s_itemsocket_scroll_error_invalid_scroll));
                return;
            }

            ItemSocketScrollError error = IsCompatibleScroll(item, metadata);
            if (error != none) {
                session.Send(ItemSocketScrollPacket.Error(error));
                return;
            }

            // This should never happen
            if (item.Socket == null) {
                session.Send(ItemSocketScrollPacket.Error(s_itemsocket_scroll_error_server_fail_unlock_socket));
                return;
            }
        }

        // The scroll's chance out of 10000 (the server pack's successProb; the dialog shows it, from UseScroll).
        // A fail has taken the scroll and opens nothing (chosen here: the trade deduction is not applied either).
        // The scroll and the sockets it opens are one store (ItemChange), and so is the scroll of a fail: the roll
        // cannot be had again by a server stop.
        bool success = Succeeds(metadata, Random.Shared.Next(10000));
        Item? unlocked = success ? item.Clone() : null;
        if (unlocked != null) {
            Unlock(unlocked, metadata);
        }
        if (!ItemChange.Store(session, item, unlocked, [(scrollUid, 1)])) {
            session.Send(ItemSocketScrollPacket.Error(s_itemsocket_scroll_error_server_fail_consume_scroll));
            return;
        }
        session.Send(ItemSocketScrollPacket.Unlock(item, success));
        if (!success) {
            // The scroll's is the only unlock that can fail (the socket page's has no rate): 23200034 "Fail at
            // socket expansion {0} time(s)" counts it, where 23200032-33 name the gear and skin page's unlocks.
            session.ConditionUpdate(ConditionType.socket_unlock_fail);
        }
    }

    // The scroll opens its socket count. A scroll with tradableCountDeduction (a bool in the client's
    // CItemSocketScrollData) takes the item's trades left: UIItemSocketScrollDialog::FUN_140f66680 warns with
    // s_itemsocket_scroll_tradableCountDeduction_desc ("accessories with unlocked sockets are untradable"). The item
    // loses all its trades left, not one. A tradable copy (type 0) is tradeable at any count, as retail and the
    // client's rule by type have it (11600126 at count 0 is rule 4), so it keeps its Trade bit and stays tradeable
    // at 0 trades; the types that limit trades with LimitTrade (0x10) become untradeable at 0 (TradeRules.IsTradeable).
    public static bool Succeeds(ItemSocketScrollMetadata metadata, int roll) => roll < metadata.SuccessRate;

    public static void Unlock(Item item, ItemSocketScrollMetadata metadata) {
        item.Socket!.UnlockSlots = metadata.SocketCount;
        if (metadata.TradableCountDeduction == 0 || item.Transfer == null) {
            return;
        }
        item.Transfer.RemainTrades = 0;
    }

    // The client's checks in its order (FUN_140627450, itemsocketsystemutil.cpp:294): usePart 8, slot 5, rank 6,
    // level 7, no socket 3, nothing locked 4. The usePart test (FUN_140627930) passes when the scroll's part mask has
    // the item's kind, 2 for an item with a skinType and 1 for the rest. CItemSocketScrollData's ctor sets the mask
    // to 1 and its Read never stores the usePart it parses (exe 0x140624810 keeps the OR in a stack local), so the
    // client refuses every item with a skinType whatever the row says. The scroll can open no more than it has
    // (11) is the server's own check after the client's.
    private static ItemSocketScrollError IsCompatibleScroll(Item item, ItemSocketScrollMetadata metadata) {
        if (item.Metadata.Property.SkinType != 0) {
            return s_itemsocket_scroll_error_impossible_usepart;
        }
        if (!metadata.ItemTypes.Contains(item.Type.Type)) {
            return s_itemsocket_scroll_error_impossible_slot;
        }
        if (!metadata.Rarities.Contains(item.Rarity)) {
            return s_itemsocket_scroll_error_impossible_rank;
        }
        if (!ScrollRules.SocketLevelAllowed(item.Metadata.Limit.Level, metadata.MinLevel, metadata.MaxLevel)) {
            return s_itemsocket_scroll_error_impossible_level;
        }
        if (item.Socket == null || item.Socket.MaxSlots == 0) {
            return s_itemsocket_scroll_error_invalid_disable;
        }
        if (item.Socket.UnlockSlots >= item.Socket.MaxSlots) {
            return s_itemsocket_scroll_error_socket_unlock_all;
        }
        if (item.Socket.UnlockSlots >= metadata.SocketCount) {
            return s_itemsocket_scroll_error_already_socket_unlock;
        }

        return none;
    }
}
