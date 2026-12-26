using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Shop;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Tools;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Game.Packets;

public static class BeautyPacket {
    private enum Command : byte {
        BeautyShop = 0,
        DyeShop = 1,
        SaveShop = 2,
        Error = 8,
        Voucher = 9,
        RandomHair = 11,
        RandomHairResult = 12,
        StartList = 13,
        ListCount = 14,
        ListHair = 15,
        SaveHair = 16,
        SaveHairExtended = 17,
        DeleteHair = 18,
        SaveSlots = 20,
        ApplySavedHair = 21,
    }

    // styleSlots and savedStyles: the saved style slots the character owns and the styles saved in them. The
    // client counts its saves up from savedStyles and refuses a save with extension once that reaches its
    // slot maximum (UIBeautyShopDialog::OnBeautyShopPacket, uibeautyshopdialog.cpp:1518-1519, 1748).
    public static ByteWriter BeautyShop(BeautyShop shop, int styleSlots = 0, int savedStyles = 0) {
        var pWriter = Packet.Of(SendOp.Beauty);
        pWriter.Write<Command>(Command.BeautyShop);
        pWriter.WriteClass<BeautyShop>(shop);
        pWriter.WriteBeautyShopItems(shop.Items, (byte) Math.Clamp(styleSlots, 0, 255), (byte) Math.Clamp(savedStyles, 0, 255));

        return pWriter;
    }

    public static ByteWriter DyeShop(BeautyShop shop) {
        var pWriter = Packet.Of(SendOp.Beauty);
        pWriter.Write<Command>(Command.DyeShop);
        pWriter.WriteClass<BeautyShop>(shop);

        return pWriter;
    }

    public static ByteWriter SaveShop(BeautyShop shop) {
        var pWriter = Packet.Of(SendOp.Beauty);
        pWriter.Write<Command>(Command.SaveShop);
        pWriter.WriteClass<BeautyShop>(shop);

        return pWriter;
    }

    public static ByteWriter Error(BeautyError error) {
        var pWriter = Packet.Of(SendOp.Beauty);
        pWriter.Write<Command>(Command.Error);
        pWriter.WriteInt(ClientCodes.Of(error));

        return pWriter;
    }

    public static ByteWriter Voucher(int itemId, int amount) {
        var pWriter = Packet.Of(SendOp.Beauty);
        pWriter.Write<Command>(Command.Voucher);
        pWriter.WriteInt(itemId);
        pWriter.WriteInt(amount);

        return pWriter;
    }

    public static ByteWriter RandomHair(int prevHairId, int newHairId) {
        var pWriter = Packet.Of(SendOp.Beauty);
        pWriter.Write<Command>(Command.RandomHair);
        pWriter.WriteInt(prevHairId);
        pWriter.WriteInt(newHairId);

        return pWriter;
    }

    // The answer to a random pick's keep or return (uibeautyshopdialog.cpp:1557): the coupon given back (0: none, the
    // new hair kept) and whether it went by mail (1) or to the bag.
    public static ByteWriter RandomHairResult(int voucherItemId, bool mailed = false) {
        var pWriter = Packet.Of(SendOp.Beauty);
        pWriter.Write<Command>(Command.RandomHairResult);
        pWriter.WriteInt(voucherItemId);
        pWriter.WriteBool(mailed);

        return pWriter;
    }

    public static ByteWriter StartList() {
        var pWriter = Packet.Of(SendOp.Beauty);
        pWriter.Write<Command>(Command.StartList);

        return pWriter;
    }

    public static ByteWriter ListCount(short count) {
        var pWriter = Packet.Of(SendOp.Beauty);
        pWriter.Write<Command>(Command.ListCount);
        pWriter.WriteShort(count);

        return pWriter;
    }

    public static ByteWriter ListHair(IList<Item> hairs) {
        var pWriter = Packet.Of(SendOp.Beauty);
        pWriter.Write<Command>(Command.ListHair);
        pWriter.WriteShort((short) hairs.Count);
        for (int i = 0; i < hairs.Count; i++) {
            Item hair = hairs[i];
            if (hair.Appearance is not HairAppearance appearance) {
                throw new InvalidOperationException($"Loading invalid hair: {hair.Id},{hair.Uid}");
            }

            pWriter.WriteInt(hair.Id);
            pWriter.WriteLong(hair.Uid);
            pWriter.WriteInt(i);
            pWriter.WriteLong(hair.CreationTime);
            // CItem::ReadProxyFromPacket (item.cpp:806) reads only the proxy, not the whole item body:
            // CHairExtraData::vfunc_6 (itemextradata.cpp:659), the colour then 2 x (float, vec3, vec3).
            pWriter.WriteClass<HairAppearance>(appearance);
        }

        return pWriter;
    }

    // extended: the save also extended the style slots (17). slot: the index the style window gives the new row, its
    // place at the end of the list (the saved styles before it); the window shows it as the row's "idx"
    // (UIBeautyShopStyleDialog::FUN_140f05a80, FUN_140f096f0).
    public static ByteWriter SaveHair(Item currentHair, Item hairCopy, bool extended = false, byte slot = 0) {
        var pWriter = Packet.Of(SendOp.Beauty);
        pWriter.WriteByte((byte) (extended ? Command.SaveHairExtended : Command.SaveHair));
        pWriter.WriteLong(currentHair.Uid);
        pWriter.WriteLong(hairCopy.Uid);
        pWriter.WriteByte(slot);
        pWriter.WriteLong(hairCopy.CreationTime);

        return pWriter;
    }

    public static ByteWriter DeleteHair(long uid) {
        var pWriter = Packet.Of(SendOp.Beauty);
        pWriter.Write<Command>(Command.DeleteHair);
        pWriter.WriteLong(uid);

        return pWriter;
    }

    public static ByteWriter SaveSlots(short extraSlots) {
        var pWriter = Packet.Of(SendOp.Beauty);
        pWriter.Write<Command>(Command.SaveSlots);
        pWriter.WriteByte(); // TODO: unknown
        pWriter.WriteShort(extraSlots);

        return pWriter;
    }

    public static ByteWriter ApplySavedHair() {
        var pWriter = Packet.Of(SendOp.Beauty);
        pWriter.Write<Command>(Command.ApplySavedHair);

        return pWriter;
    }

    private static void WriteBeautyShopItems(this IByteWriter pWriter, BeautyShopItem[] items, byte styleSlots, byte savedStyles) {
        pWriter.WriteByte(styleSlots);
        pWriter.WriteByte(savedStyles);
        if (!ClientVersion.IsGms2) {
            pWriter.WriteLong(); // KMS2 sends a date here (yyyymmddhhmmss as a number); the client sends this value back in the random hair request (sub-type 7)
        }
        pWriter.WriteShort((short) items.Length);
        foreach (BeautyShopItem item in items) {
            pWriter.WriteInt(item.Id);
            pWriter.Write<ShopItemLabel>(item.SaleTag);
            pWriter.WriteShort(item.RequiredLevel);
            pWriter.WriteInt(item.AchievementId);
            pWriter.WriteByte(item.AchievementRank);
            pWriter.WriteClass<BeautyShopCost>(item.Cost);
        }
    }
}
