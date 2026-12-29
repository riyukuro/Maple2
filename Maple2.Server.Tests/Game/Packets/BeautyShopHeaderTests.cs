using Maple2.Model.Enum;
using Maple2.Model.Game.Shop;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Packets;
using Maple2.Tools;

namespace Maple2.Server.Tests.Game.Packets;

// Beauty sub 0 as UIBeautyShopDialog::OnBeautyShopPacket reads it (uibeautyshopdialog.cpp:1510): the shop
// (CBeautyShopDataCli::Read, npcshopdata.cpp:2134), the style slot count, the saved style count, a long, the items.
public class BeautyShopHeaderTests {
    private static BeautyShop Shop(bool random) {
        var cost = new BeautyShopCostMetadata(ShopCurrencyType.Meret, 170, "", 0);
        return new BeautyShop(new BeautyShopMetadata(508, BeautyShopCategory.Hair, cost, cost, random, false,
            20300246, 20300244, ItemTag.beauty_hair_special, [], []), []);
    }

    // The item tag of the shop's voucher, in the client's own numbers: CItemDataTable::InitItemTags of the KMS client
    // (itemdatatable.cpp:1255-1260), the server's numbers for the global one. A recorded KMS2 head of shop 508 has 17;
    // the recorded global heads have 16, 19, 17, 20 and 18 for shops 500, 501, 504, 505 and 506 and 0 for 509 and 510.
    [TestCase(500, ItemTag.beauty_face, 12, 16)]
    [TestCase(501, ItemTag.beauty_skin, 15, 19)]
    [TestCase(504, ItemTag.beauty_hair, 13, 17)]
    [TestCase(505, ItemTag.beauty_makeup, 16, 20)]
    [TestCase(506, ItemTag.beauty_itemcolor, 14, 18)]
    [TestCase(507, ItemTag.None, 0, 0)]
    [TestCase(508, ItemTag.beauty_hair_special, 17, 21)]
    [TestCase(509, ItemTag.None, 0, 0)]
    [TestCase(510, ItemTag.None, 0, 0)]
    [TestCase(601, ItemTag.None, 0, 0)]
    public void TheShopNamesTheTagOfItsOwnVoucher(int shopId, ItemTag tag, int kms, int global) {
        var cost = new BeautyShopCostMetadata(ShopCurrencyType.Meret, 170, "", 0);
        var shop = new BeautyShop(new BeautyShopMetadata(shopId, BeautyShopCategory.Hair, cost, cost, false, false, 0, 0, tag, [], []), []);
        foreach (ByteWriter packet in new[] { BeautyPacket.BeautyShop(shop, 30, 0), BeautyPacket.DyeShop(shop), BeautyPacket.SaveShop(shop) }) {
            var reader = new ByteReader(packet.ToArray(), 0);
            reader.Skip(2 + 1 + 1 + 4 + 4 + 4 + 1 + 4); // op, sub-type, type, shop, category, voucher, random, returned voucher
            Assert.That(reader.ReadInt(), Is.EqualTo(ClientVersion.IsGms2 ? global : kms));
        }
    }

    [TestCase(true, 30, 0)]
    [TestCase(false, 36, 4)]
    public void TheShopCarriesTheRandomFlagAndTheStyleSlotCounts(bool random, int slots, int saved) {
        var reader = new ByteReader(BeautyPacket.BeautyShop(Shop(random), slots, saved).ToArray(), 0);

        Assert.That(reader.Read<SendOp>(), Is.EqualTo(SendOp.Beauty));
        Assert.That(reader.ReadByte(), Is.EqualTo(0));
        reader.ReadByte(); // shop type
        Assert.That(reader.ReadInt(), Is.EqualTo(508));
        Assert.That(reader.ReadInt(), Is.EqualTo((int) BeautyShopCategory.Hair));
        Assert.That(reader.ReadInt(), Is.EqualTo(20300244));
        Assert.That(reader.ReadBool(), Is.EqualTo(random));
        Assert.That(reader.ReadInt(), Is.EqualTo(20300246));
        Assert.That(reader.ReadInt(), Is.EqualTo(ClientVersion.IsGms2 ? 21 : 17));
        Assert.That(reader.ReadByte(), Is.EqualTo(0));
        for (int i = 0; i < 2; i++) {
            Assert.That(reader.ReadByte(), Is.EqualTo((byte) ShopCurrencyType.Meret));
            Assert.That(reader.ReadInt(), Is.EqualTo(0));
            Assert.That(reader.ReadInt(), Is.EqualTo(170));
            Assert.That(reader.ReadString(), Is.EqualTo(""));
        }
        Assert.That(reader.ReadByte(), Is.EqualTo(slots));
        Assert.That(reader.ReadByte(), Is.EqualTo(saved));
        if (!ClientVersion.IsGms2) Assert.That(reader.ReadLong(), Is.EqualTo(0)); // the sale value the global client does not read
        Assert.That(reader.ReadShort(), Is.EqualTo(0));
        Assert.That(reader.Available, Is.EqualTo(0));
    }

    [Test]
    public void SlotCountsAreClampedToAByte() {
        byte[] packet = BeautyPacket.BeautyShop(Shop(false), 300, -1).ToArray();
        Assert.That(packet[^(ClientVersion.IsGms2 ? 4 : 12)], Is.EqualTo(255));
        Assert.That(packet[^(ClientVersion.IsGms2 ? 3 : 11)], Is.EqualTo(0));
    }
}
