using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Tools;

namespace Maple2.Server.Core.Formulas;

public static class Shop {
    // Client: CItemData::GetSellPrice (commonfiles/itemdata.cpp:1508). The item's price of the rarity; for
    // equipment (property type 1) without a skin type, a price of 0 at level limit 57 and up is the constant
    // SellPrice<Rarity>Max, and every equipment price is multiplied in float by the multicontrol
    // equipmentSellPrice factor of the rarity (1 where the locale's table has no row) and cut to a whole number.
    // The global client takes the constant wherever the item has no custom price above 0 (its CItemData::GetSellPrice,
    // 0x1403450b0): the ordinary price of such equipment is never paid from level limit 57 up.
    public static long SellPrice(ItemMetadata metadata, int rarity, ConstantsTable constants) {
        return SellPrice(metadata, rarity, constants, ClientVersion.IsGms2);
    }

    public static long SellPrice(ItemMetadata metadata, int rarity, ConstantsTable constants, bool global) {
        long price = ListPrice(metadata, rarity);
        if (metadata.Property.Type != 1) {
            return price;
        }

        if (metadata.Property.SkinType == 0 && (global ? CustomPrice(metadata, rarity) : price) == 0 && metadata.Limit.Level >= 57) {
            price = constants.SellPriceMax(rarity);
        }
        return (long) ((float) price * constants.EquipmentSellPriceFactor(rarity));
    }

    // The client's item data has one price list; the server data has two (price, priceCustom). Chosen here:
    // priceCustom where it is above 0, else price, which gives the prices the client's own item data lists.
    // A rarity outside the list has no price.
    private static long ListPrice(ItemMetadata metadata, int rarity) {
        long[] prices = metadata.Property.SellPrices;
        if (rarity < 1) {
            return 0;
        }
        long custom = CustomPrice(metadata, rarity);
        if (custom > 0) {
            return custom;
        }
        return rarity <= prices.Length ? prices[rarity - 1] : 0;
    }

    // The custom price of the rarity, 0 where none above 0 is listed.
    private static long CustomPrice(ItemMetadata metadata, int rarity) {
        long[] custom = metadata.Property.CustomSellPrices;
        return rarity >= 1 && rarity <= custom.Length ? Math.Max(custom[rarity - 1], 0) : 0;
    }
}
