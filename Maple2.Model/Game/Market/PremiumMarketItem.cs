using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;

namespace Maple2.Model.Game;

// Active random-sale pick for a type 7 (random payback) or type 8 (random discount) premium product:
// CDBPremiumProduct::Read (meratmarketbasketinfo.cpp:589-595) and CMeratMarketMan::OnRandomCouponPick (meratmarketman.cpp:2581).
public readonly record struct RandomSalePick(int SaleId, int Rate, byte EffectLevel, long SaleDay);

public class PremiumMarketItem : MarketItem {
    public int Id => Metadata.Id;
    public byte ProductType => Metadata.ProductType == 0 ? (byte) 1 : Metadata.ProductType;
    // A limited set (type 3): one buy at the set's price gives all its contents (AdditionalQuantities), not its own item.
    public bool IsSet => ProductType == 3;
    public readonly MeretMarketItemMetadata Metadata;
    public readonly PremiumMarketPromoData? PromoData;
    public IList<PremiumMarketItem> AdditionalQuantities { get; set; }

    public PremiumMarketItem(MeretMarketItemMetadata marketItemMetadata, ItemMetadata metadata) : base(metadata) {
        AdditionalQuantities = new List<PremiumMarketItem>();
        Metadata = marketItemMetadata;
        PromoData = new PremiumMarketPromoData {
            Name = Metadata.PromoName,
            StartTime = Metadata.PromoStartTime,
            EndTime = Metadata.PromoEndTime,
        };
        TabId = Metadata.TabId;
        Price = Metadata.Price;
    }

    public override void WriteTo(IByteWriter writer) {
        writer.WriteInt(Id);
        writer.WriteByte();
        writer.WriteUnicodeString(Name);
        writer.WriteByte(ProductType);
        writer.WriteInt(Metadata.ParentId);
        writer.WriteInt();
        writer.WriteInt();
        writer.WriteByte();
        writer.Write<MeretMarketItemSaleTag>(Metadata.SaleTag);
        writer.Write<MeretMarketCurrencyType>(Metadata.CurrencyType);
        writer.WriteLong(Price);
        writer.WriteLong(Metadata.SalePrice);
        writer.WriteBool(Metadata.Giftable);
        writer.WriteLong(Metadata.SaleStartTime);
        writer.WriteLong(Metadata.SaleEndTime);
        writer.WriteInt(); // Another flag
        writer.WriteInt();
        // The client's buy limit: the scope (0 = no limit; else the s_meratmarket_limited_buylimit line shows it),
        // the count and the reset type. noRestock is not one of these.
        writer.Write<CashBuyLimitType>(Metadata.BuyLimitType);
        writer.WriteInt(Metadata.BuyLimitMax);
        writer.Write<ResetType>(Metadata.BuyLimitReset);
        writer.WriteShort(Metadata.RequireMinLevel);
        writer.WriteShort(Metadata.RequireMaxLevel);
        writer.Write<JobFilterFlag>(Metadata.JobRequirement);
        writer.WriteInt(ItemMetadata.Id);
        writer.WriteByte(Metadata.Rarity);
        writer.WriteInt(Metadata.Quantity);
        writer.WriteInt(Metadata.DurationInDays);
        writer.WriteInt(Metadata.BonusQuantity);
        writer.WriteInt(TabId);
        writer.WriteInt(Metadata.LimitCount);
        writer.WriteByte();
        writer.Write<MeretMarketBannerTag>(Metadata.BannerTag);
        writer.WriteString(Metadata.Banner);
        writer.WriteString();
        writer.WriteByte();
        writer.WriteByte();
        writer.WriteInt();
        writer.WriteByte();
        writer.WriteInt(Metadata.RequireAchievementId);
        writer.WriteInt(Metadata.RequireAchievementRank);
        writer.WriteInt();
        writer.WriteBool(Metadata.PcCafe);
        writer.WriteByte();
        writer.WriteInt();

    }
}
