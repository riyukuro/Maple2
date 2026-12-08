using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Game.Packets;

// Cash 0x00AD, read by the client's CCashMarketMan::OnCash (client/ms2/cashinventorybag.cpp). The server has no
// cash products and no cash balance, so the lists are empty and the balance is 0.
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
    public static ByteWriter Products(IReadOnlyList<CashProduct> products) {
        var pWriter = Packet.Of(SendOp.Cash);
        pWriter.Write<Command>(Command.Products);
        pWriter.WriteInt(products.Count);
        foreach (CashProduct product in products) {
            pWriter.WriteInt(product.Id);
            pWriter.WriteInt(product.SalePrice);

            pWriter.WriteInt(product.Id);
            pWriter.WriteUnicodeString(product.Name);
            pWriter.WriteInt(product.ItemId);
            pWriter.WriteByte(1); // rarity
            pWriter.WriteLong(product.Price);
            pWriter.WriteLong(product.SalePrice);
            pWriter.WriteByte(product.SaleTag);
            pWriter.WriteByte(1);
            pWriter.WriteByte(1);
            pWriter.WriteInt(product.Slot);
            pWriter.WriteInt(product.Page);
            pWriter.WriteBool(product.GiftAllowed);
            pWriter.WriteBool(product.Refundable);
            pWriter.WriteLong(product.ListTime);
            pWriter.WriteLong(product.Start);
            pWriter.WriteLong(product.End);
            pWriter.WriteByte(product.LimitType);
            pWriter.WriteInt(product.LimitTotal);
            pWriter.WriteInt(CashTestCatalog.Sold(product));
        }

        return pWriter;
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

    // A refund's refusal: the code only (the client reads three more ints after code 1, which is not sent here).
    public static ByteWriter RefundError(int code) {
        var pWriter = Packet.Of(SendOp.Cash);
        pWriter.Write<Command>(Command.RefundResult);
        pWriter.WriteInt(code);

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

    // Code 1, the page asked for and the bought products of that page: a count, then one product each. None here.
    public static ByteWriter Inventory(int page) {
        var pWriter = Packet.Of(SendOp.Cash);
        pWriter.Write<Command>(Command.Inventory);
        pWriter.WriteInt(1);
        pWriter.WriteInt(page);
        pWriter.WriteInt(0);

        return pWriter;
    }

    // Sent once at login. With false the menu's cash shop button shows a notice and does not open the window.
    public static ByteWriter Enabled(bool enabled) {
        var pWriter = Packet.Of(SendOp.Cash);
        pWriter.Write<Command>(Command.Enabled);
        pWriter.WriteBool(enabled);

        return pWriter;
    }
}
