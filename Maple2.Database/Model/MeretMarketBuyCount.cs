using Maple2.Model.Game;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maple2.Database.Model;

// How often a limited product of the Meret Market (MeretMarketItemMetadata.BuyLimitType, LimitCount) was bought: by an
// account, by a character, or by all buyers (Owner None, OwnerId 0: the stock of a limited set). Count holds the buys
// since the start of the limit's window as of LastBuy (unix seconds); a row whose LastBuy is before the running window
// counts as 0, so no reset touches the table. A product without a limit has no row.
internal class MeretMarketBuyCount {
    public CashBuyLimitType Owner { get; set; }
    public long OwnerId { get; set; }
    public int MarketId { get; set; }
    public int Count { get; set; }
    public long LastBuy { get; set; }

    public static void Configure(EntityTypeBuilder<MeretMarketBuyCount> builder) {
        builder.ToTable("meret-market-buy-count");
        builder.HasKey(count => new { count.Owner, count.OwnerId, count.MarketId });
    }
}
