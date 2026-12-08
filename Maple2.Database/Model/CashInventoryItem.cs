using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maple2.Database.Model;

internal class CashInventoryItem {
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

    [return: NotNullIfNotNull(nameof(other))]
    public static implicit operator CashInventoryItem?(Maple2.Model.Game.CashInventoryItem? other) {
        if (other == null) {
            return null;
        }
        return new CashInventoryItem {
            Id = other.Id,
            SubId = other.SubId,
            AccountId = other.AccountId,
            ProductId = other.ProductId,
            ItemId = other.ItemId,
            Rarity = other.Rarity,
            ProductName = other.ProductName,
            Price = other.Price,
            UnitPrice = other.UnitPrice,
            Quantity = other.Quantity,
            GiftAllowed = other.GiftAllowed,
            Refundable = other.Refundable,
            GiftAccepted = other.GiftAccepted,
            SenderName = other.SenderName,
            GiftMessage = other.GiftMessage,
            PurchaseTime = other.PurchaseTime,
        };
    }

    [return: NotNullIfNotNull(nameof(other))]
    public static implicit operator Maple2.Model.Game.CashInventoryItem?(CashInventoryItem? other) {
        if (other == null) {
            return null;
        }
        return new Maple2.Model.Game.CashInventoryItem {
            Id = other.Id,
            SubId = other.SubId,
            AccountId = other.AccountId,
            ProductId = other.ProductId,
            ItemId = other.ItemId,
            Rarity = other.Rarity,
            ProductName = other.ProductName,
            Price = other.Price,
            UnitPrice = other.UnitPrice,
            Quantity = other.Quantity,
            GiftAllowed = other.GiftAllowed,
            Refundable = other.Refundable,
            GiftAccepted = other.GiftAccepted,
            SenderName = other.SenderName,
            GiftMessage = other.GiftMessage,
            PurchaseTime = other.PurchaseTime,
        };
    }

    public static void Configure(EntityTypeBuilder<CashInventoryItem> builder) {
        builder.ToTable("cash-inventory");
        builder.HasKey(item => item.Id);
        builder.Property(item => item.Id).ValueGeneratedOnAdd();
        builder.Property(item => item.ProductName).IsRequired().HasMaxLength(255);
        builder.Property(item => item.SenderName).IsRequired().HasMaxLength(64);
        builder.Property(item => item.GiftMessage).IsRequired().HasMaxLength(512);
        builder.HasIndex(item => item.AccountId);
        builder.HasOne<Account>()
            .WithMany()
            .HasForeignKey(item => item.AccountId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
