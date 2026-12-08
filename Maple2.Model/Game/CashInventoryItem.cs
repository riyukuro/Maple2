namespace Maple2.Model.Game;

// One bought or gifted product held in an account's cash shop inventory until picked up (mode 7) or refunded (mode 4).
// Wire format: CCashInventoryProduct::Read (commonfiles/cashproductdata.cpp:215).
public class CashInventoryItem {
    public int Id { get; set; }
    public int SubId { get; set; } = 1;
    public long AccountId { get; set; }
    public int ProductId { get; set; }
    public int ItemId { get; set; }
    public byte Rarity { get; set; } = 1;
    public string ProductName { get; set; } = string.Empty;
    public long Price { get; set; }
    public long UnitPrice { get; set; }
    public int Quantity { get; set; }
    public bool GiftAllowed { get; set; }
    public bool Refundable { get; set; }
    public bool GiftAccepted { get; set; }
    public string SenderName { get; set; } = string.Empty;
    public string GiftMessage { get; set; } = string.Empty;
    public long PurchaseTime { get; set; }
}
