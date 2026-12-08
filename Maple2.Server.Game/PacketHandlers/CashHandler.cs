using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.PacketHandlers;

// Cash 0x006A: the cash shop window. When it opens the client asks for the balance (1), the products on sale (0)
// and page 1 of the bought products (5 + int page), in that order (UICashShopDialog::OnLoadComplete,
// client/ms2/uicashshopdialog.cpp:424); its page buttons send 5 again. Each gets its answer, as in KMS2. Without the
// test catalog (Target.CashTestCatalog, off by default) the server has no cash products, so the window lists none and
// the other requests (2 buy, 3 gift, 4, 6 and 7 for a bought product), which need a listed product, are read as far as
// their mode and logged. With it on, the window lists the CashTestCatalog products and shows the merets as its
// balance; a buy (2) takes the merets and puts the item in the bag, a gift (3) takes them and mails the item to the
// receiver. There is no cash inventory to take a bought product from, so a refund (4) and a pickup (7) answer that no
// such product is there, and a gift accept (6) is not answered, as in the client.
public class CashHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.Cash;

    private enum Command : byte {
        Products = 0,
        Balance = 1,
        Buy = 2,
        Gift = 3,
        Refund = 4,
        Inventory = 5,
        AcceptGift = 6,
        Pickup = 7,
    }

    // The answer codes the client reads in CCashMarketMan::OnCash (client/ms2/cashinventorybag.cpp:304) and the message each
    // one shows (client/commonfiles/commonstringtable.cpp:4272, strings 0xa68..0xa9c).
    // Mode 2 (buy) and mode 3 (gift) result codes (cashinventorybag.cpp:681, :751).
    private const int ErrorUnknown = 0;                   // default: purchase_unknown / gift_unknown
    private const int ErrorSoldOut = 3;                   // 0xa7d purchase_total_sale_count_over
    private const int ErrorLackMeret = 0x2f08;            // 0xa88 purchase_lack_balance
    private const int GiftErrorNotGiftable = 0x1a;        // 0xa80 purchase_invalid_gift_product
    // Mode 8 general errors, a command byte and a code (cashinventorybag.cpp:466, :954).
    private const int GeneralErrorInvalidGiftName = 0x67; // 0xa6d invalid_gift_name
    private const int GeneralErrorSameAccount = 0x68;     // 0xa6e same_account
    private const int GeneralErrorNoEmptySlot = 0x69;     // 0xa6f no_empty_slot
    private const int GeneralErrorNotPurchaseDate = 0x6a; // 0xa71 not_purchase_date
    private const int GeneralErrorNullProduct = 0x6d;     // 0xa74 null_cash_product_data
    // Mode 4 (refund) and mode 7 (pickup): no such product in the cash inventory (:834, :931).
    private const int RefundNoInventory = 7;              // 0xa95 refund_no_inventory
    private const int PickupNoInventory = 2;              // 0xa8f inventory_pickup_no_inventory

    // A refusal: a mode 8 general error when General, else the code of the buy (2) or gift (3) answer.
    private readonly record struct Refusal(bool General, int Code);

    private static int orderId = 0x51000000;

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.Products:
                session.Send(Target.CashTestCatalog ? CashPacket.Products(CashTestCatalog.Products) : CashPacket.Products());
                return;
            case Command.Balance:
                session.Send(CashPacket.Balance(Target.CashTestCatalog ? (int) Math.Min(session.Currency.Meret, int.MaxValue) : 0));
                return;
            case Command.Inventory:
                session.Send(CashPacket.Inventory(packet.ReadInt()));
                return;
            case Command.Buy when Target.CashTestCatalog:
                HandleBuy(session, packet.ReadInt(), packet.ReadInt());
                return;
            case Command.Gift when Target.CashTestCatalog:
                HandleGift(session, packet.ReadInt(), packet.ReadInt(), packet.ReadUnicodeString(), packet.ReadUnicodeString());
                return;
            case Command.Refund when Target.CashTestCatalog:
                session.Send(CashPacket.RefundError(RefundNoInventory));
                return;
            case Command.Pickup when Target.CashTestCatalog:
                session.Send(CashPacket.PickupError(PickupNoInventory));
                return;
            case Command.AcceptGift when Target.CashTestCatalog:
                return;
            default:
                Logger.Debug("Cash {Command} from {CharacterId}: no cash products", (byte) command, session.CharacterId);
                return;
        }
    }

    // The checks both a buy and a gift make before anything is taken: the quantity, the product, its sale time and its
    // stock. Null with the refusal when one fails: the client's own checks answer a product it does not know with
    // general error 0x6d and one outside its sale time with 0x6a (FUN_140b06680, cashinventorybag.cpp:425).
    private static CashProduct? Check(int productId, int quantity, out Refusal refusal) {
        refusal = default;
        if (quantity < 1 || quantity > CashTestCatalog.MaxQuantity) {
            refusal = new Refusal(false, ErrorUnknown);
            return null;
        }
        CashProduct? product = CashTestCatalog.Find(productId);
        if (product == null) {
            refusal = new Refusal(true, GeneralErrorNullProduct);
            return null;
        }
        if (!CashTestCatalog.OnSale(product, DateTimeOffset.UtcNow.ToUnixTimeSeconds())) {
            refusal = new Refusal(true, GeneralErrorNotPurchaseDate);
            return null;
        }
        if (CashTestCatalog.Remaining(product) < quantity) {
            refusal = new Refusal(false, ErrorSoldOut);
            return null;
        }
        return product;
    }

    private static Item? CreateItem(GameSession session, CashProduct product, int quantity) {
        if (!session.ItemMetadata.TryGet(product.ItemId, out ItemMetadata? metadata) || quantity > Math.Max(1, metadata.Property.SlotMax)) {
            return null;
        }
        return new Item(metadata, 1, quantity);
    }

    private void HandleBuy(GameSession session, int productId, int quantity) {
        CashProduct? product = Check(productId, quantity, out Refusal refusal);
        if (product == null) {
            session.Send(refusal.General ? CashPacket.Error((byte) Command.Buy, refusal.Code) : CashPacket.BuyError(refusal.Code));
            return;
        }
        Item? item = CreateItem(session, product, quantity);
        if (item == null) {
            session.Send(CashPacket.BuyError(ErrorUnknown));
            return;
        }
        if (!session.Item.Inventory.HasRoomFor(item)) {
            session.Send(CashPacket.Error((byte) Command.Buy, GeneralErrorNoEmptySlot));
            return;
        }
        // The price is held (taken, not yet shown) and the wallet and the item are stored in one transaction
        // (TrySavePurchase); a buy that is not stored gives nothing, and the merets and the stock are put back before
        // the account lock is given back (undo), so a session save waiting for the lock writes the old balance.
        long price = (long) product.SalePrice * quantity;
        if (!CashTestCatalog.TryReserve(product, quantity)) {
            session.Send(CashPacket.BuyError(ErrorSoldOut));
            return;
        }
        if (!session.Currency.TryTakeMeret(price, notify: false)) {
            CashTestCatalog.Release(product, quantity);
            session.Send(CashPacket.BuyError(ErrorLackMeret));
            return;
        }
        Item? bagRow = null;
        bool bagFull = false;
        bool stored = session.TrySavePurchase(db => {
            if (!session.Item.Inventory.HasRoomFor(item)) {
                bagFull = true;
                return false;
            }
            bagRow = db.CreateItem(session.CharacterId, item);
            return bagRow != null;
        }, refused: () => bagFull, undo: () => {
            session.Currency.ReturnMeret(price);
            CashTestCatalog.Release(product, quantity);
        }, out _);
        if (!stored || bagRow == null) {
            if (!bagFull) {
                Logger.Error("Cash buy of {ProductId} not stored, nothing given or charged CharacterId={CharacterId}", product.Id, session.CharacterId);
            }
            session.Send(bagFull ? CashPacket.Error((byte) Command.Buy, GeneralErrorNoEmptySlot) : CashPacket.BuyError(ErrorUnknown));
            return;
        }
        session.Currency.NotifyMeretTaken(price);
        // The room was checked in the transaction; a bag filled meanwhile gets the stored row by mail.
        if (!session.Item.Inventory.Add(bagRow, true)) {
            bool mailed = session.Item.MailHeldItem(bagRow);
            Logger.Error("Cash item {ItemId} x{Amount} (paid {Price}) not added to the bag of {CharacterId}: {Outcome}",
                bagRow.Id, bagRow.Amount, price, session.CharacterId, mailed ? "mailed" : "not mailed, the row stays the character's");
        }
        session.Send(CashPacket.BuyResult(Interlocked.Increment(ref orderId), product.Id));
        session.Send(CashPacket.Balance((int) Math.Min(session.Currency.Meret, int.MaxValue)));
    }

    private void HandleGift(GameSession session, int productId, int quantity, string receiverName, string message) {
        void Fail(int code) => session.Send(CashPacket.GiftResult(code, receiverName));
        void General(int code) => session.Send(CashPacket.Error((byte) Command.Gift, code));

        CashProduct? product = Check(productId, quantity, out Refusal refusal);
        if (product == null) {
            if (refusal.General) {
                General(refusal.Code);
            } else {
                Fail(refusal.Code);
            }
            return;
        }
        if (!product.GiftAllowed) {
            Fail(GiftErrorNotGiftable);
            return;
        }
        // The message goes into the receiver's mail, whose content cap bounds it.
        if (message.Length > MailRules.MaxContentLength) {
            Fail(ErrorUnknown);
            return;
        }
        Item? item = CreateItem(session, product, quantity);
        if (item == null) {
            Fail(ErrorUnknown);
            return;
        }

        // The lookup's connection is given back before the store, which takes its own behind the account lock.
        (long AccountId, long CharacterId, string Name)? receiver;
        using (GameStorage.Request db = session.GameStorage.Context()) {
            receiver = string.IsNullOrWhiteSpace(receiverName) ? null : db.FindCharacterByName(receiverName, skipPendingDelete: true);
        }
        if (receiver == null) {
            General(GeneralErrorInvalidGiftName);
            return;
        }
        if (receiver.Value.AccountId == session.AccountId) {
            General(GeneralErrorSameAccount);
            return;
        }

        long price = (long) product.SalePrice * quantity;
        if (!CashTestCatalog.TryReserve(product, quantity)) {
            Fail(ErrorSoldOut);
            return;
        }
        if (!session.Currency.TryTakeMeret(price, notify: false)) {
            CashTestCatalog.Release(product, quantity);
            Fail(ErrorLackMeret);
            return;
        }
        long receiverId = receiver.Value.CharacterId;
        Mail? mail = null;
        bool stored = session.TrySavePurchase(save => {
            mail = MeretMarketHandler.WriteGiftMail(save, receiverId, session.PlayerName, message, item);
            return mail != null;
        }, undo: () => {
            session.Currency.ReturnMeret(price);
            CashTestCatalog.Release(product, quantity);
        });
        if (!stored || mail == null) {
            Logger.Error("Cash gift of {ProductId} to {CharacterId} not stored, nothing given or charged", product.Id, receiverId);
            Fail(ErrorUnknown);
            return;
        }
        session.Currency.NotifyMeretTaken(price);
        try {
            session.World.MailNotification(new MailNotificationRequest {
                CharacterId = receiverId,
                MailId = mail.Id,
            });
        } catch { /* ignored: the mail is there at the next mailbox load */ }
        session.Send(CashPacket.GiftResult(1, receiver.Value.Name));
        session.Send(CashPacket.Balance((int) Math.Min(session.Currency.Meret, int.MaxValue)));
    }
}
