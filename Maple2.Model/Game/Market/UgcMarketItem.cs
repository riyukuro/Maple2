using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Tools.Extensions;

namespace Maple2.Model.Game;

public class UgcMarketItem(ItemMetadata metadata) : MarketItem(metadata) {
    public long Id { get; init; }
    public required UgcMarketListingStatus Status { get; set; }
    public required long ListingEndTime { get; set; }
    public required long PromotionEndTime { get; set; }
    public required long SellerAccountId { get; init; }
    public required long SellerCharacterId { get; init; }
    public required string SellerCharacterName { get; init; }
    public required string Description { get; set; }
    public required string[] Tags { get; set; } = [];
    public required UgcItemLook Look { get; init; }
    public required ItemBlueprint Blueprint { get; init; }
    // A score listing's score (UGCMarketMusicScore); empty for a design, whose look is in Look.
    public UgcItemMusicScore MusicScore = new();
    public bool IsMusicScore => MusicScore.ItemUid != 0;
    // The product's name: a design's look name, a score's title.
    public string Name => IsMusicScore ? MusicScore.Title : Look.Name;
    // What a market search looks for: the text in the name, the description or a tag, in any case.
    public bool HasText(string text) =>
        Name.Contains(text, StringComparison.OrdinalIgnoreCase) || Description.Contains(text, StringComparison.OrdinalIgnoreCase)
                                                                || Tags.Any(tag => tag.Contains(text, StringComparison.OrdinalIgnoreCase));
    public UgcMarketHomeCategory Category = UgcMarketHomeCategory.None;
    // The kind of an expired listing (CUgcMarketProduct+0x70): StoppedKind when the owner stopped the sale
    // (uimeratmarketdialog.cpp:6245 logs it), FreeRelistKind when the time ran out and the free first relist is still
    // unused; the remove button then offers the free relist (OnClickRemoveSale, :4490) instead of the paid one.
    public byte RelistKind { get; set; }
    // The free relist was taken: a later expiry offers the paid relist only.
    public bool FreeRelistUsed { get; set; }

    public const byte StoppedKind = 1;
    public const byte FreeRelistKind = 3;

    // A listing on sale whose time has run out becomes expired; true when this changed it.
    public bool ExpireIfEnded(long now) {
        if (Status != UgcMarketListingStatus.Active || ListingEndTime > now) {
            return false;
        }
        Status = UgcMarketListingStatus.Expired;
        RelistKind = FreeRelistUsed ? (byte) 0 : FreeRelistKind;
        return true;
    }

    public override void WriteTo(IByteWriter writer) {
        writer.WriteInt();
        writer.WriteLong(Id);
        writer.WriteInt();
        writer.WriteLong(Id);
        writer.Write<UgcMarketListingStatus>(Status);
        writer.WriteInt(ItemMetadata.Id);
        writer.WriteInt(TabId);
        writer.Write<GenderFilterFlag>(ItemMetadata.Limit.Gender.FilterFlag());
        writer.WriteInt();
        writer.WriteLong(Price);
        writer.WriteInt();
        writer.WriteInt();
        writer.WriteInt(SalesCount);
        writer.WriteInt();
        writer.WriteLong(CreationTime);
        writer.WriteLong(CreationTime);
        writer.WriteLong(ListingEndTime);
        writer.WriteInt(RelistKind);
        writer.WriteLong(PromotionEndTime);
        writer.WriteLong();
        writer.WriteLong(CreationTime);
        writer.WriteInt();
        writer.WriteLong(SellerAccountId);
        writer.WriteLong(SellerCharacterId);
        writer.WriteUnicodeString();
        writer.WriteUnicodeString(SellerCharacterName);
        writer.WriteUnicodeString(string.Join(",", string.Join(",", Tags) + ", " + Name));
        writer.WriteUnicodeString(Description);
        writer.WriteUnicodeString(SellerCharacterName);
        writer.WriteClass<UgcItemLook>(Look);
        writer.WriteClass<UgcItemMusicScore>(MusicScore);
        writer.WriteClass<ItemBlueprint>(Blueprint);
        writer.Write<UgcMarketHomeCategory>(Category);
    }
}
