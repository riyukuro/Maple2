using System.Diagnostics.CodeAnalysis;
using Maple2.Model.Game;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maple2.Database.Model;

internal class CashBuyLimitHistory {
    public long Id { get; set; }
    public long AccountId { get; set; }
    public long CharacterId { get; set; }
    public byte LimitType { get; set; }
    public int ProductId { get; set; }
    public int Count { get; set; }
    public long ItemUid { get; set; }
    public long PurchaseTime { get; set; }

    [return: NotNullIfNotNull(nameof(other))]
    public static implicit operator CashBuyLimitHistory?(CashBuyLimitRecord? other) {
        if (other == null) {
            return null;
        }
        return new CashBuyLimitHistory {
            Id = other.Id,
            AccountId = other.AccountId,
            CharacterId = other.CharacterId,
            LimitType = (byte) other.LimitType,
            ProductId = other.ProductId,
            Count = other.Count,
            ItemUid = other.ItemUid,
            PurchaseTime = other.PurchaseTime,
        };
    }

    [return: NotNullIfNotNull(nameof(other))]
    public static implicit operator CashBuyLimitRecord?(CashBuyLimitHistory? other) {
        if (other == null) {
            return null;
        }
        return new CashBuyLimitRecord {
            Id = other.Id,
            AccountId = other.AccountId,
            CharacterId = other.CharacterId,
            LimitType = (CashBuyLimitType) other.LimitType,
            ProductId = other.ProductId,
            Count = other.Count,
            ItemUid = other.ItemUid,
            PurchaseTime = other.PurchaseTime,
        };
    }

    public static void Configure(EntityTypeBuilder<CashBuyLimitHistory> builder) {
        builder.ToTable("cash-buy-limit-history");
        builder.HasKey(row => row.Id);
        builder.Property(row => row.Id).ValueGeneratedOnAdd();
        builder.HasIndex(row => new { row.AccountId, row.ProductId });
        builder.HasIndex(row => new { row.AccountId, row.ItemUid });
        builder.HasOne<Account>()
            .WithMany()
            .HasForeignKey(row => row.AccountId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
