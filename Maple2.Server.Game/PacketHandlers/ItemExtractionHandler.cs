using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools;

namespace Maple2.Server.Game.PacketHandlers;

public class ItemExtractionHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.ItemExtractionScroll;

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required TableMetadataStorage TableMetadata { private get; init; }
    // ReSharper restore All
    #endregion

    // With ItemExtraction off the client does not open the scroll's dialog (InvenSlot, invenslot.cpp:1012), the only
    // sender (uiitemextractionscrolldialog.cpp:282).
    public const string Feature = "ItemExtraction";

    public override void Handle(GameSession session, IByteReader packet) {
        long anvilItemUid = packet.ReadLong();
        long sourceItemUid = packet.ReadLong();
        if (!session.ServerTableMetadata.FeatureTable.IsOn(Feature)) {
            return;
        }

        Item? sourceItem;
        Item? resultItem;
        IReadOnlyList<(long Uid, int Amount)>? anvils;
        lock (session.Item) {
            Item? anvil = session.Item.Inventory.Get(anvilItemUid);
            sourceItem = session.Item.Inventory.Get(sourceItemUid);

            // Every refusal is answered: the dialog leaves its waiting state on any reply (vfunc_79 calls vfunc_67
            // after the result, uiitemextractionscrolldialog.cpp:273). A missing anvil gets the lack-of-anvils notice.
            if (anvil?.Metadata.Property.Tag != ItemTag.ItemExtraction) {
                session.Send(ItemExtractionPacket.InsufficientAnvils());
                return;
            }
            // Global mode refuses an expired source too: its look would come out as an item without an end. This is the
            // server's own rule; neither client's dialog looks at the date (KMS2 0x140e4a920), so KMS2 mode has none.
            if (sourceItem is not { GlamorForges: > 0 } || (ClientVersion.IsGms2 && sourceItem.IsExpired())
                || !TableMetadata.ItemExtractionTable.Entries.TryGetValue(sourceItem.Id, out ItemExtractionTable.Entry? entry)) {
                session.Send(ItemExtractionPacket.Refused());
                return;
            }

            resultItem = session.Field?.ItemDrop.CreateItem(entry.ResultItemId);
            if (resultItem == null) {
                session.Send(ItemExtractionPacket.Refused());
                return;
            }
            MarkExtracted(resultItem);
            CopyAppearance(sourceItem, resultItem);

            // The result goes to its own tab (an outfit for a skin), not always to gear.
            if (!session.Item.Inventory.CanAdd(resultItem, resultItem.Amount)) {
                session.Send(ItemExtractionPacket.FullInventory());
                return;
            }

            anvils = session.Item.Inventory.PlanConsume([new IngredientInfo(ItemTag.ItemExtraction, entry.ScrollCount)]);
            if (anvils == null) {
                session.Send(ItemExtractionPacket.InsufficientAnvils());
                return;
            }
        }

        // The anvils, the source's lowered forge count and the result's row are stored in one transaction (StoredGift),
        // or nothing is spent. Before, the result's row was written first at no owner and the rest waited for the
        // next session save.
        StoredGift? gift = StoredGift.Store(session, [resultItem], anvils,
            alsoSave: db => SaveForged(session, db, sourceItem),
            afterCommit: () => sourceItem.GlamorForges--,
            writeBack: db => StoredGift.WriteItemBack(session, db, sourceItem));
        if (gift == null) {
            Logger.Error("Extraction result {ItemId} not stored for {CharacterId}, nothing spent", resultItem.Id, session.CharacterId);
            session.Send(ItemExtractionPacket.Refused());
            return;
        }

        Item result = gift.Row(resultItem);
        gift.Hand(holder => result = holder);
        session.Send(ItemExtractionPacket.Extract(sourceItem.Uid, sourceItem.GlamorForges, result));
    }

    // Writes the source as the extraction leaves it; memory follows at the commit.
    private static bool SaveForged(GameSession session, GameStorage.Request db, Item source) {
        lock (session.Item) {
            if (source.GlamorForges <= 0 || session.Item.Inventory.Get(source.Uid) != source) {
                return false;
            }
            source.GlamorForges--;
            try {
                return db.SaveItems(session.CharacterId, source);
            } finally {
                source.GlamorForges++;
            }
        }
    }

    // The result takes the source's appearance, its dye with it: the preview copies the source's extra data into the
    // result (spScroll->GetProxy()->vfunc_3(spItem->GetProxy()), uiitemextractionscrolldialog.cpp:353; the proxy is
    // the CItemExtraData of CItemData::CreateExtraData, itemdata.cpp:1430, the server's ItemAppearance). An
    // appearance of another kind gets the colour only (chosen here; every
    // extraction row pairs items of one item type).
    internal static void CopyAppearance(Item source, Item result) {
        if (source.Appearance == null) {
            return;
        }
        if (result.Appearance == null || result.Appearance.GetType() == source.Appearance.GetType()) {
            result.Appearance = source.Appearance.Clone();
            return;
        }
        result.Appearance.Color = source.Appearance.Color;
    }

    // The client shows the result as it will be (UIItemExtractionScrollDialog, the preview of the selected item): its
    // CItemTransfer gets SetSocketTransferFlag(false) (m_b42, the sockets may not move) and FUN_140635300 (m_b3F, it
    // may not be dismantled).
    internal static void MarkExtracted(Item item) {
        if (item.Transfer == null) {
            return;
        }
        item.Transfer.SocketTransfer = false;
        item.Transfer.DisableBreak = true;
    }
}
