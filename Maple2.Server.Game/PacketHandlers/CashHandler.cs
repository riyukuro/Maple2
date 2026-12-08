using System.Runtime.CompilerServices;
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
// balance; a buy (2) takes the merets, records a row in the buyer's cash inventory (cash-inventory) and pushes page 1
// of the inventory packet (5); a gift (3) takes them and records a row in the receiver's cash inventory; refund (4)
// refunds an un-picked-up refundable non-gift purchase within 7 days; accept gift (6) marks a received gift
// acknowledged with no reply; and pickup (7) moves a row from cash inventory into the character's bag.
public class CashHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.Cash;

    // 0x1e slots per cash inventory page (CashInventoryBag::vfunc_10, cashinventorybag.cpp:217; uicashshopdialog.cpp:815).
    public const int InventoryPageSize = 30;
    // 7-day refund window (s_cashshop_refund: items kept in cash storage can be refunded within 7 days of purchase).
    public const long RefundWindowSeconds = 7L * 24 * 60 * 60;
    public const int MaxGiftMessageLength = 512;

    internal Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;

    private readonly ConditionalWeakTable<GameSession, StrongBox<int>> sessionPages = new();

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
    private const int GeneralErrorNoEmptySlotPickupJp = 0x76; // 0xa70 no_empty_slot_pickup_jp
    // Mode 4 (refund) and mode 7 (pickup) result codes (cashinventorybag.cpp:826, :929).
    private const int RefundDisableRefund = 2;            // 0xa93 refund_disable_refund
    private const int RefundOverDate = 4;                 // 0xa94 refund_over_date
    private const int RefundNoInventory = 7;              // 0xa95 refund_no_inventory
    private const int RefundGift = 8;                     // 0xa96 refund_gift
    private const int PickupNoInventory = 2;              // 0xa8f inventory_pickup_no_inventory
    private const int PickupLackCount = 3;                // 0xa90 inventory_pickup_lackcount

    // A refusal: a mode 8 general error when General, else the code of the buy (2) or gift (3) answer.
    private readonly record struct Refusal(bool General, int Code);

    private static int ClampedMeret(GameSession session) => (int) Math.Min(session.Currency.Meret, int.MaxValue);

    private int GetCurrentPage(GameSession session) => sessionPages.TryGetValue(session, out StrongBox<int>? box) ? box.Value : 1;

    private void SetCurrentPage(GameSession session, int page) {
        if (page >= 1) {
            sessionPages.GetOrCreateValue(session).Value = page;
        }
    }

    private void SendInventoryPage(GameSession session, int page) {
        IReadOnlyList<CashInventoryItem> rows;
        using (GameStorage.Request db = session.GameStorage.Context()) {
            rows = db.GetCashInventoryPage(session.AccountId, page, InventoryPageSize);
        }
        session.Send(CashPacket.Inventory(page, rows));
    }

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.Products:
                session.Send(Target.CashTestCatalog ? CashPacket.Products(CashTestCatalog.Products) : CashPacket.Products());
                return;
            case Command.Balance:
                session.Send(CashPacket.Balance(Target.CashTestCatalog ? ClampedMeret(session) : 0));
                return;
            case Command.Inventory: {
                int page = packet.ReadInt();
                if (!Target.CashTestCatalog) {
                    session.Send(CashPacket.Inventory(page));
                    return;
                }
                SetCurrentPage(session, page);
                SendInventoryPage(session, page);
                return;
            }
            case Command.Buy when Target.CashTestCatalog:
                HandleBuy(session, packet.ReadInt(), packet.ReadInt());
                return;
            case Command.Gift when Target.CashTestCatalog:
                HandleGift(session, packet.ReadInt(), packet.ReadInt(), packet.ReadUnicodeString(), packet.ReadUnicodeString());
                return;
            case Command.Refund when Target.CashTestCatalog:
                HandleRefund(session, packet.ReadInt(), packet.ReadInt(), packet.ReadInt());
                return;
            case Command.Pickup when Target.CashTestCatalog:
                HandlePickup(session, packet.ReadInt(), packet.ReadInt(), packet.ReadInt(), packet.ReadByte());
                return;
            case Command.AcceptGift when Target.CashTestCatalog:
                HandleAcceptGift(session, packet.ReadInt(), packet.ReadInt());
                return;
            default:
                Logger.Debug("Cash {Command} from {CharacterId}: no cash products", (byte) command, session.CharacterId);
                return;
        }
    }

    // The checks both a buy and a gift make before anything is taken: the quantity, the product, its sale time and its
    // stock. Null with the refusal when one fails: the client's own checks answer a product it does not know with
    // general error 0x6d and one outside its sale time with 0x6a (FUN_140b06680, cashinventorybag.cpp:425).
    private CashProduct? Check(int productId, int quantity, out Refusal refusal) {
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
        if (!CashTestCatalog.OnSale(product, UtcNow().ToUnixTimeSeconds())) {
            refusal = new Refusal(true, GeneralErrorNotPurchaseDate);
            return null;
        }
        if (CashTestCatalog.Remaining(product) < quantity) {
            refusal = new Refusal(false, ErrorSoldOut);
            return null;
        }
        return product;
    }

    private static Item? CreateItem(GameSession session, CashProduct product, int quantity) =>
        CreateItem(session, product.ItemId, rarity: 1, quantity);

    private static Item? CreateItem(GameSession session, int itemId, byte rarity, int quantity) {
        if (!session.ItemMetadata.TryGet(itemId, out ItemMetadata? metadata) || quantity > Math.Max(1, metadata.Property.SlotMax)) {
            return null;
        }
        return new Item(metadata, Math.Max((byte) 1, rarity), quantity);
    }

    private void HandleBuy(GameSession session, int productId, int quantity) {
        CashProduct? product = Check(productId, quantity, out Refusal refusal);
        if (product == null) {
            session.Send(refusal.General ? CashPacket.Error((byte) Command.Buy, refusal.Code) : CashPacket.BuyError(refusal.Code));
            return;
        }
        if (CreateItem(session, product, quantity) == null) {
            session.Send(CashPacket.BuyError(ErrorUnknown));
            return;
        }
        // The price is held (taken, not yet shown) and the wallet and cash inventory row are stored in one transaction
        // (TrySavePurchase); a buy that is not stored records nothing, and the merets and the stock are put back before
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
        long now = UtcNow().ToUnixTimeSeconds();
        CashInventoryItem? storedRow = null;
        bool stored = session.TrySavePurchase(db => {
            storedRow = db.CreateCashInventoryItem(new CashInventoryItem {
                AccountId = session.AccountId,
                ProductId = product.Id,
                ItemId = product.ItemId,
                Rarity = 1,
                ProductName = product.Name,
                Price = product.Price,
                UnitPrice = product.SalePrice,
                Quantity = quantity,
                GiftAllowed = product.GiftAllowed,
                Refundable = product.Refundable,
                PurchaseTime = now,
            });
            return storedRow != null;
        }, undo: () => {
            session.Currency.ReturnMeret(price);
            CashTestCatalog.Release(product, quantity);
        });
        if (!stored || storedRow == null) {
            Logger.Error("Cash buy of {ProductId} not stored, nothing given or charged CharacterId={CharacterId}", product.Id, session.CharacterId);
            session.Send(CashPacket.BuyError(ErrorUnknown));
            return;
        }
        session.Currency.NotifyMeretTaken(price);
        session.Send(CashPacket.BuyResult(storedRow.Id, product.Id));
        session.Send(CashPacket.Balance(ClampedMeret(session)));
        SetCurrentPage(session, 1);
        SendInventoryPage(session, 1);
    }

    private static int ValidateRefund(CashInventoryItem row, int count, long now) {
        if (!string.IsNullOrEmpty(row.SenderName)) {
            return RefundGift;
        }
        if (!row.Refundable) {
            return RefundDisableRefund;
        }
        if (now - row.PurchaseTime > RefundWindowSeconds) {
            return RefundOverDate;
        }
        if (count > row.Quantity) {
            return ErrorUnknown;
        }
        return 0;
    }

    private void HandleRefund(GameSession session, int serial, int subId, int count) {
        if (count < 1) {
            session.Send(CashPacket.RefundError(ErrorUnknown));
            return;
        }

        CashInventoryItem? preview;
        using (GameStorage.Request db = session.GameStorage.Context()) {
            preview = db.GetCashInventoryItem(session.AccountId, serial, subId);
        }
        if (preview == null) {
            session.Send(CashPacket.RefundError(RefundNoInventory));
            return;
        }

        long now = UtcNow().ToUnixTimeSeconds();
        int previewError = ValidateRefund(preview, count, now);
        if (previewError != 0) {
            session.Send(CashPacket.RefundError(previewError));
            return;
        }

        // The merets go into the wallet only inside TrySavePurchase after the row is consumed under the account lock,
        // so no timed save or racing spend can observe an unconfirmed refund while the row is still present.
        (long Meso, long Meret, long GameMeret) added = default;
        CashInventoryItem? consumed = null;
        int refusalCode = ErrorUnknown;
        bool rowRefused = false;
        bool stored = session.TrySavePurchase(db => {
            if (!db.TryConsumeCashInventoryItem(session.AccountId, serial, subId, count,
                    row => ValidateRefund(row, count, now), out consumed, out int err)) {
                if (err != 0) {
                    rowRefused = true;
                    refusalCode = err switch {
                        -1 => RefundNoInventory,
                        -2 => ErrorUnknown,
                        _ => err,
                    };
                }
                return false;
            }
            long refundAmount = checked(consumed!.UnitPrice * count);
            added = session.Currency.AddUnsent(0, refundAmount, 0);
            return db.SaveCurrency(session.Player);
        }, refused: () => rowRefused, undo: () => {
            if (added != default) {
                session.Currency.TakeBackAdded(added);
            }
        }, out _);

        if (!stored || consumed == null) {
            if (!rowRefused) {
                Logger.Error("Cash refund of Serial={Serial} SubId={SubId} not stored AccountId={AccountId}", serial, subId, session.AccountId);
            }
            session.Send(CashPacket.RefundError(rowRefused ? refusalCode : ErrorUnknown));
            return;
        }

        if (CashTestCatalog.Find(consumed.ProductId) is { } product) {
            CashTestCatalog.Release(product, count);
        }
        session.Currency.NotifyAdded(added);
        session.Send(CashPacket.RefundResult(serial, subId, count));
        session.Send(CashPacket.Balance(ClampedMeret(session)));
        SendInventoryPage(session, GetCurrentPage(session));
    }

    private void HandlePickup(GameSession session, int serial, int subId, int count, byte flag) {
        int noSlotCode = flag == 1 ? GeneralErrorNoEmptySlotPickupJp : GeneralErrorNoEmptySlot;
        if (count < 1) {
            session.Send(CashPacket.PickupError(ErrorUnknown));
            return;
        }

        CashInventoryItem? preview;
        using (GameStorage.Request db = session.GameStorage.Context()) {
            preview = db.GetCashInventoryItem(session.AccountId, serial, subId);
        }
        if (preview == null) {
            session.Send(CashPacket.PickupError(PickupNoInventory));
            return;
        }
        if (count > preview.Quantity) {
            session.Send(CashPacket.PickupError(PickupLackCount));
            return;
        }

        Item? item = CreateItem(session, preview.ItemId, preview.Rarity, count);
        if (item == null) {
            session.Send(CashPacket.PickupError(ErrorUnknown));
            return;
        }
        if (!session.Item.Inventory.HasRoomFor(item)) {
            session.Send(CashPacket.Error((byte) Command.Pickup, noSlotCode));
            return;
        }

        CashInventoryItem? consumed = null;
        Item? bagRow = null;
        bool bagFull = false;
        bool rowRefused = false;
        int refusalCode = ErrorUnknown;
        bool stored = session.TrySavePurchase(db => {
            if (!session.Item.Inventory.HasRoomFor(item)) {
                bagFull = true;
                return false;
            }
            if (!db.TryConsumeCashInventoryItem(session.AccountId, serial, subId, count, validate: null, out consumed, out int err)) {
                if (err != 0) {
                    rowRefused = true;
                    refusalCode = err == -1 ? PickupNoInventory : PickupLackCount;
                }
                return false;
            }
            bagRow = db.CreateItem(session.CharacterId, item);
            return bagRow != null;
        }, refused: () => bagFull || rowRefused, out _);

        if (!stored || bagRow == null || consumed == null) {
            if (bagFull) {
                session.Send(CashPacket.Error((byte) Command.Pickup, noSlotCode));
            } else if (rowRefused) {
                session.Send(CashPacket.PickupError(refusalCode));
            } else {
                Logger.Error("Cash pickup of Serial={Serial} SubId={SubId} not stored CharacterId={CharacterId}", serial, subId, session.CharacterId);
                session.Send(CashPacket.PickupError(ErrorUnknown));
            }
            return;
        }

        // The room was checked in the transaction; a bag filled meanwhile gets the stored row by mail.
        if (!session.Item.Inventory.Add(bagRow, true)) {
            bool mailed = session.Item.MailHeldItem(bagRow);
            Logger.Error("Cash pickup item {ItemId} x{Amount} not added to the bag of {CharacterId}: {Outcome}",
                bagRow.Id, bagRow.Amount, session.CharacterId, mailed ? "mailed" : "not mailed, the row stays the character's");
        }
        session.Send(CashPacket.PickupResult(serial, subId, count, consumed.ProductId));
        SendInventoryPage(session, GetCurrentPage(session));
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
        if (message.Length > MaxGiftMessageLength) {
            Fail(ErrorUnknown);
            return;
        }
        if (CreateItem(session, product, quantity) == null) {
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
        long receiverAccountId = receiver.Value.AccountId;
        long now = UtcNow().ToUnixTimeSeconds();
        CashInventoryItem? giftRow = null;
        bool stored = session.TrySavePurchase(save => {
            giftRow = save.CreateCashInventoryItem(new CashInventoryItem {
                AccountId = receiverAccountId,
                ProductId = product.Id,
                ItemId = product.ItemId,
                Rarity = 1,
                ProductName = product.Name,
                Price = product.Price,
                UnitPrice = product.SalePrice,
                Quantity = quantity,
                GiftAllowed = product.GiftAllowed,
                Refundable = product.Refundable,
                GiftAccepted = false,
                SenderName = session.PlayerName,
                GiftMessage = message,
                PurchaseTime = now,
            });
            return giftRow != null;
        }, undo: () => {
            session.Currency.ReturnMeret(price);
            CashTestCatalog.Release(product, quantity);
        });
        if (!stored || giftRow == null) {
            Logger.Error("Cash gift of {ProductId} to AccountId={AccountId} not stored, nothing given or charged", product.Id, receiverAccountId);
            Fail(ErrorUnknown);
            return;
        }
        session.Currency.NotifyMeretTaken(price);
        session.Send(CashPacket.GiftResult(1, receiver.Value.Name));
        session.Send(CashPacket.Balance(ClampedMeret(session)));
    }

    // Mode 6 (SendCashMode6, cashinventorybag.cpp:408): marks a received gift acknowledged (m_nB8 = 1) with no reply.
    private static void HandleAcceptGift(GameSession session, int serial, int subId) {
        using GameStorage.Request db = session.GameStorage.Context();
        db.AcceptCashGift(session.AccountId, serial, subId);
    }
}
