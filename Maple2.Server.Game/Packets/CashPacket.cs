using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Game.Packets;

// Cash 0x00AD, read by the client's CCashMarketMan::OnCash (client/ms2/cashinventorybag.cpp).
public static class CashPacket {
    private enum Command : byte {
        Products = 0,
        Balance = 1,
        BuyResult = 2,
        GiftResult = 3,
        RefundResult = 4,
        Inventory = 5,
        PickupResult = 7,
        Error = 8,
        Enabled = 9,
        BuyLimitHistory = 0xC9,
        BuyLimitUpdate = 0xCA,
    }

    // The products on sale: a count, then one product each. None here.
    public static ByteWriter Products() {
        var pWriter = Packet.Of(SendOp.Cash);
        pWriter.Write<Command>(Command.Products);
        pWriter.WriteInt(0);

        return pWriter;
    }

    // The test catalog's products (CCashSaleProduct::Read, commonfiles/cashproductdata.cpp:179): a count, then per product
    // its key and its sale price, and the product's data (CCashProductData::Read, :118).
    public static ByteWriter Products(IReadOnlyList<CashProduct> products, IReadOnlyDictionary<int, int>? personalBought = null) {
        var pWriter = Packet.Of(SendOp.Cash);
        pWriter.Write<Command>(Command.Products);
        pWriter.WriteInt(products.Count);
        foreach (CashProduct product in products) {
            int limitSold = SoldForProduct(product, personalBought);
            pWriter.WriteInt(product.Id);
            pWriter.WriteInt(product.SalePrice);
            WriteProductData(
                pWriter,
                product.Id,
                product.Name,
                product.ItemId,
                rarity: 1,
                product.Price,
                product.SalePrice,
                product.SaleTag,
                product.Slot,
                product.Page,
                product.GiftAllowed,
                product.Refundable,
                product.ListTime,
                product.Start,
                product.End,
                product.LimitType,
                product.LimitTotal,
                limitSold);
        }

        return pWriter;
    }

    private static int SoldForProduct(CashProduct product, IReadOnlyDictionary<int, int>? personalBought) {
        if (product.LimitType == 3) {
            int globalSold = CashTestCatalog.Sold(product);
            // The client reads this field only as soldout = LimitSold >= LimitTotal (uicashshopdialog.cpp:862); it is
            // never shown as a number. So the personal count only matters once it reaches the personal cap (then the
            // row is sold out for this character); below the cap the global stock alone decides, even when the
            // character bought LimitTotal or more of a product whose personal cap is above the stock.
            if (personalBought != null && product.HasBuyLimit
                && personalBought.TryGetValue(product.Id, out int bought)
                && bought >= product.EffectiveBuyLimitMax) {
                return Math.Max(globalSold, product.LimitTotal);
            }
            return globalSold;
        }
        if (product.LimitType is (byte) CashBuyLimitType.Account or (byte) CashBuyLimitType.Character) {
            return personalBought?.GetValueOrDefault(product.Id) ?? 0;
        }
        return 0;
    }

    // CCashProductData::Read (commonfiles/cashproductdata.cpp:118).
    private static void WriteProductData(
        ByteWriter pWriter, int productId, string name, int itemId, byte rarity, long price, long salePrice,
        byte saleTag, int slot, int page, bool giftAllowed, bool refundable, long listTime, long start, long end,
        byte limitType, int limitTotal, int limitSold) {
        pWriter.WriteInt(productId);
        pWriter.WriteUnicodeString(name);
        pWriter.WriteInt(itemId);
        pWriter.WriteByte(rarity);
        pWriter.WriteLong(price);
        pWriter.WriteLong(salePrice);
        pWriter.WriteByte(saleTag);
        pWriter.WriteByte(1);
        pWriter.WriteByte(1);
        pWriter.WriteInt(slot);
        pWriter.WriteInt(page);
        pWriter.WriteBool(giftAllowed);
        pWriter.WriteBool(refundable);
        pWriter.WriteLong(listTime);
        pWriter.WriteLong(start);
        pWriter.WriteLong(end);
        pWriter.WriteByte(limitType);
        pWriter.WriteInt(limitTotal);
        pWriter.WriteInt(limitSold);
    }

    // Code 1 of a buy (CCashMarketMan::OnCash, cashinventorybag.cpp:304): the order, then the products bought, which the window
    // takes out of its basket.
    public static ByteWriter BuyResult(int orderId, params int[] productIds) {
        var pWriter = Packet.Of(SendOp.Cash);
        pWriter.Write<Command>(Command.BuyResult);
        pWriter.WriteInt(1);
        pWriter.WriteInt(orderId);
        pWriter.WriteInt(productIds.Length);
        foreach (int productId in productIds) {
            pWriter.WriteInt(productId);
        }

        return pWriter;
    }

    // A refused buy: the code only, one of the cases the client reads.
    public static ByteWriter BuyError(int code) {
        var pWriter = Packet.Of(SendOp.Cash);
        pWriter.Write<Command>(Command.BuyResult);
        pWriter.WriteInt(code);

        return pWriter;
    }

    // A gift's answer (CCashMarketMan::OnCash, cashinventorybag.cpp:304): the code and the receiver's name, read for every code.
    public static ByteWriter GiftResult(int code, string receiver) {
        var pWriter = Packet.Of(SendOp.Cash);
        pWriter.Write<Command>(Command.GiftResult);
        pWriter.WriteInt(code);
        pWriter.WriteUnicodeString(receiver);

        return pWriter;
    }

    // A general cash shop error, a command byte and a code (CCashMarketMan::OnCash mode 8, cashinventorybag.cpp:954 -> :466).
    public static ByteWriter Error(byte command, int code) {
        var pWriter = Packet.Of(SendOp.Cash);
        pWriter.Write<Command>(Command.Error);
        pWriter.WriteByte(command);
        pWriter.WriteInt(code);

        return pWriter;
    }

    // A refund's success (CCashMarketMan::FUN_140b084f0, cashinventorybag.cpp:814): code 1, serial, sub id, count.
    public static ByteWriter RefundResult(int serial, int subId, int count) {
        var pWriter = Packet.Of(SendOp.Cash);
        pWriter.Write<Command>(Command.RefundResult);
        pWriter.WriteInt(1);
        pWriter.WriteInt(serial);
        pWriter.WriteInt(subId);
        pWriter.WriteInt(count);

        return pWriter;
    }

    // A refund's refusal: the code only (the client reads three more ints after code 1).
    public static ByteWriter RefundError(int code) {
        var pWriter = Packet.Of(SendOp.Cash);
        pWriter.Write<Command>(Command.RefundResult);
        pWriter.WriteInt(code);

        return pWriter;
    }

    // A pickup's success (CCashMarketMan::FUN_140b08ab0, cashinventorybag.cpp:893): code 1, serial, sub id, count, product id.
    public static ByteWriter PickupResult(int serial, int subId, int count, int productId) {
        var pWriter = Packet.Of(SendOp.Cash);
        pWriter.Write<Command>(Command.PickupResult);
        pWriter.WriteInt(1);
        pWriter.WriteInt(serial);
        pWriter.WriteInt(subId);
        pWriter.WriteInt(count);
        pWriter.WriteInt(productId);

        return pWriter;
    }

    // A pickup's refusal: the code only (code 1 is followed by four ints).
    public static ByteWriter PickupError(int code) {
        var pWriter = Packet.Of(SendOp.Cash);
        pWriter.Write<Command>(Command.PickupResult);
        pWriter.WriteInt(code);

        return pWriter;
    }

    // Code 1 and the balance the window shows.
    public static ByteWriter Balance(int cash) {
        var pWriter = Packet.Of(SendOp.Cash);
        pWriter.Write<Command>(Command.Balance);
        pWriter.WriteInt(1);
        pWriter.WriteInt(cash);

        return pWriter;
    }

    // Code 1, the page asked for and the bought products of that page (CCashInventoryProduct::Read,
    // commonfiles/cashproductdata.cpp:215).
    public static ByteWriter Inventory(int page) => Inventory(page, []);

    public static ByteWriter Inventory(int page, IReadOnlyList<CashInventoryItem> items) {
        var pWriter = Packet.Of(SendOp.Cash);
        pWriter.Write<Command>(Command.Inventory);
        pWriter.WriteInt(1);
        pWriter.WriteInt(page);
        pWriter.WriteInt(items.Count);
        foreach (CashInventoryItem row in items) {
            pWriter.WriteInt(row.SubId);
            pWriter.WriteInt(row.Id);
            pWriter.WriteInt(row.ProductId);
            pWriter.WriteInt(row.Quantity);
            pWriter.WriteByte(row.GiftAccepted ? (byte) 1 : (byte) 0);
            pWriter.WriteUnicodeString(row.SenderName);
            pWriter.WriteUnicodeString(row.GiftMessage);

            CashProduct? catalog = Target.CashTestCatalog ? CashTestCatalog.Find(row.ProductId) : null;
            WriteProductData(
                pWriter,
                row.ProductId,
                row.ProductName,
                row.ItemId,
                row.Rarity,
                row.Price,
                row.UnitPrice,
                catalog?.SaleTag ?? 0,
                catalog?.Slot ?? 0,
                catalog?.Page ?? 0,
                row.GiftAllowed,
                row.Refundable,
                catalog?.ListTime ?? row.PurchaseTime,
                catalog?.Start ?? row.PurchaseTime,
                catalog?.End ?? CashTestCatalog.Forever,
                catalog?.LimitType ?? 0,
                catalog?.LimitTotal ?? 0,
                catalog != null ? CashTestCatalog.Sold(catalog) : 0);
        }

        return pWriter;
    }

    // Sent once at login. With false the menu's cash shop button shows a notice and does not open the window.
    public static ByteWriter Enabled(bool enabled) {
        var pWriter = Packet.Of(SendOp.Cash);
        pWriter.Write<Command>(Command.Enabled);
        pWriter.WriteBool(enabled);

        return pWriter;
    }

    // Mode 0xC9: full buy-limit history (CCashMarketMan::FUN_140b06bd0, cashinventorybag.cpp:528-545;
    // CMarketBuyLimitHistory::Read @0x140268e70, unit_140268b20_marketbuylimithistory.cpp:81-94).
    public static ByteWriter BuyLimitHistory(IReadOnlyList<CashBuyLimitHistoryEntry> entries) {
        var pWriter = Packet.Of(SendOp.Cash);
        pWriter.Write<Command>(Command.BuyLimitHistory);
        pWriter.WriteInt(entries.Count);
        foreach (CashBuyLimitHistoryEntry entry in entries) {
            pWriter.WriteByte(1);
            pWriter.WriteLong(entry.AccountId);
            pWriter.WriteLong(entry.CharacterId);
            pWriter.WriteByte((byte) entry.Type);
            pWriter.WriteInt(entry.ProductId);
            pWriter.WriteInt(entry.Count);
            pWriter.WriteInt(entry.ItemUids.Count);
            foreach (long uid in entry.ItemUids) {
                pWriter.WriteLong(uid);
            }
        }

        return pWriter;
    }

    // Mode 0xCA: one buy-limit history row merged into the client's map (CCashMarketMan::OnBuyLimitHistoryUpdate,
    // cashinventorybag.cpp:547-567; CDBMarketBuyLimitHistory::Read @0x140268a00, unit_140268010_sharedstatemap.cpp:215-223).
    public static ByteWriter BuyLimitUpdate(CashBuyLimitHistoryRow row) {
        var pWriter = Packet.Of(SendOp.Cash);
        pWriter.Write<Command>(Command.BuyLimitUpdate);
        pWriter.WriteLong(row.AccountId);
        pWriter.WriteLong(row.CharacterId);
        pWriter.WriteByte((byte) row.Type);
        pWriter.WriteInt(row.ProductId);
        pWriter.WriteInt(row.Count);
        pWriter.WriteLong(row.ItemUid);

        return pWriter;
    }
}
