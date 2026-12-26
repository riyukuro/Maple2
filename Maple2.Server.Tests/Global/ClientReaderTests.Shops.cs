using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Shop;
using Maple2.Model.Game.Ugc;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game;
using Maple2.Tools.Extensions;
using Ms2.Net;
using Ms2.Net.Packets;
using Ms2.Net.Wire;
using ShopPacket = Maple2.Server.Game.Packets.ShopPacket;
using ReadShop = Ms2.Net.Packets.ShopPacket;
using ShopItem = Maple2.Model.Game.Shop.ShopItem;
using ShopError = Maple2.Model.Error.ShopError;
using BeautyShopItem = Maple2.Model.Metadata.BeautyShopItem;
using MeretMarketPacket = Maple2.Server.Game.Packets.MeretMarketPacket;
using SystemShopPacket = Maple2.Server.Game.Packets.SystemShopPacket;

namespace Maple2.Server.Tests.Global;

// Shops, the Meret market, the black market, the beauty shops and the trade window.
public partial class ClientReaderTests {
    private static ByteReader Request(IOutPacket packet, RecvOp op) {
        var writer = new ByteWriter();
        writer.Write<ushort>(Client.Number(packet.Op));
        if (packet is IProfileOutPacket differing) {
            differing.Write(writer, Client);
        } else {
            packet.Write(writer);
        }
        return Received(writer.ToArray(), op);
    }

    // A request as bytes, the global number first.
    private static ByteReader Received(byte[] bytes, RecvOp op) {
        WireNumbers.ReadGms2(bytes, bytes.Length);
        Assert.That((RecvOp) BitConverter.ToUInt16(bytes), Is.EqualTo(op));
        return new ByteReader(bytes, sizeof(ushort));
    }

    private static T ReadAll<T>(ByteWriter packet, Inbound op, Func<ByteReader, T> read) {
        ByteReader reader = Wire(packet, op);
        T result = read(reader);
        Assert.That(reader.Available, Is.Zero, "bytes left");
        return result;
    }

    private static ReadShop Shop(ByteWriter packet) => ReadAll(packet, Inbound.Shop, reader => ReadShop.Read(reader, Client));

    private static ShopItem Row(RestrictedBuyData? restricted = null) {
        var requirements = new ShopItemMetadata.Requirement(11, new ShopItemMetadata.Achievement(12, 13), new ShopItemMetadata.Championship(14, 15),
            new ShopItemMetadata.GuildNpc((GuildNpcType) 1, 16), new ShopItemMetadata.QuestAlliance((AllianceType) 2, 17));
        var metadata = new ShopItemMetadata(7, 254, 20000001, 3, new ShopCost { Type = ShopCurrencyType.Meret, Amount = 300, SaleAmount = 250 }, 5, "cat",
            requirements, restricted, 2, ShopItemLabel.New, "icon", true, false, 10000, false, 4);
        return new ShopItem(metadata) { Item = new Item(TestGameSession.Metadata(20000001)), StockCount = 9, StockPurchased = 2 };
    }

    [Test]
    public void ShopInfo() {
        var restock = new ShopRestockData(ResetType.Week, ShopCurrencyType.Meso, ShopCurrencyType.Meret, 0, 0, 5000, true, true, true);
        var shop = new Shop(new ShopMetadata(31, 77, "ico", (ShopFrameType) 2, true, false, true, true, true, false, true, 1700000000, true, restock)) { RestockCount = 2 };

        ReadShop read = Shop(ShopPacket.Open(shop, 11000001));
        Assert.That(read.Command, Is.Zero);
        Assert.That((read.Info.NpcId, read.Info.ShopId, read.Info.Icon, read.Info.ResetEnable), Is.EqualTo((11000001, 31, "ico", true)));
    }

    [Test]
    public void ShopProducts_HaveNoLifeTime() {
        ReadShop read = Shop(ShopPacket.LoadItems([Row(), Row()]));
        Assert.That((read.Command, read.Products.Count), Is.EqualTo((1, 2)));
        foreach (ShopProduct product in read.Products) {
            Assert.That((product.Serial, product.ItemId, (int) product.Price, (int) product.OriginalPrice, (int) product.Rarity),
                Is.EqualTo((7, 20000001, 250, 300, 3)).Or.EqualTo((7, 20000001, 300, 250, 3)));
            Assert.That(((int) product.Count, (int) product.Limit, (int) product.Bought, (int) product.Bundle), Is.EqualTo((1, 9, 4, 2)));
            Assert.That(product.Item.Id, Is.EqualTo(20000001));
        }
    }

    // CNpcShopBuyPeriod::Read of the global client (0x140406e30): bool with two i64, bool with the ranges and the days.
    [Test]
    public void ShopProduct_BuyPeriod() {
        ByteWriter plain = ShopPacket.LoadItems([Row()]);
        ByteWriter limited = ShopPacket.LoadItems([Row(new RestrictedBuyData {
            StartTime = 1700000000, EndTime = 1800000000,
            TimeRanges = [new BuyTimeOfDay(3600, 7200)],
            Days = [ShopBuyDay.Sunday, ShopBuyDay.Saturday],
        })]);

        Assert.That(limited.Length - plain.Length, Is.EqualTo(1 + 16 + 1 + 1 + 8 + 1 + 2));
        byte[] period = [1, .. BitConverter.GetBytes(1700000000L), .. BitConverter.GetBytes(1800000000L), 1, 1, .. BitConverter.GetBytes(3600),
            .. BitConverter.GetBytes(7200), 2, 1, 7];
        Assert.That(Convert.ToHexString(limited.ToArray()), Does.Contain(Convert.ToHexString(period)));
    }

    [Test]
    public void ShopAnswers() {
        Assert.That(Shop(ShopPacket.Update(7, 4)).ProductUpdate, Is.EqualTo(new ShopProductUpdate(7, 4)));
        Assert.That(Shop(ShopPacket.Buy(Row(), 5, 1500, true)).PurchaseResult, Is.EqualTo(new ShopPurchaseResult(20000001, 5, 1500, 3, true)));
        Assert.That(Shop(ShopPacket.BuyBackItemCount(3)).RepurchaseCount, Is.EqualTo(3));
        Assert.That(Shop(ShopPacket.RemoveBuyBackItem(5)).RemoveSerial, Is.EqualTo(5));
        Assert.That(Shop(ShopPacket.InstantRestock(true)).ResetResult.Success, Is.True);

        var back = new BuyBackItem { Id = 5, Item = new Item(TestGameSession.Metadata(20000001)) { Rarity = 2 }, Price = 99 };
        Shop(ShopPacket.LoadBuyBackItem(back, back));
    }

    // The global client's codes are one lower from 8 on, and 7 does not exist (uishopdialog.cpp, mode 15).
    [TestCase(ShopError.s_err_cannot_sell_item, 5)]
    [TestCase(ShopError.s_err_invalid_item, 4)]
    [TestCase(ShopError.s_err_lack_meso, 10)]
    [TestCase(ShopError.s_err_lack_merat, 11)]
    [TestCase(ShopError.s_err_inventory, 14)]
    public void ShopErrorNumbers(ShopError error, int number) {
        Assert.That(Shop(ShopPacket.Error(error, 1, 6)).Error, Is.EqualTo(new Ms2.Net.Packets.ShopError(number, 1, 6)));
    }

    [Test]
    public void SystemShopWindow() {
        var read = ReadAll(SystemShopPacket.Item(), Inbound.SystemShop, Ms2.Net.Packets.SystemShopPacket.Read);
        Assert.That((read.Type, read.Ok), Is.EqualTo(((byte) 10, true)));
    }

    private static readonly BeautyShopCostMetadata BeautyCost = new(ShopCurrencyType.Meret, 170, "", 0);

    private static BeautyShop Salon() {
        var shop = new BeautyShop(new BeautyShopMetadata(508, BeautyShopCategory.Hair, 17, BeautyCost, BeautyCost, false, false, 20300246, 20300244, ItemTag.None, [], []), [
            new BeautyShopItem(10200001, BeautyCost, 1, 12, 3, 20, ShopItemLabel.New),
            new BeautyShopItem(10200002, BeautyCost, 1, 0, 0, 0, ShopItemLabel.None),
        ]);
        return shop;
    }

    [Test]
    public void BeautyShopHeads() {
        BeautyShopPacket hair = ReadAll(BeautyPacket.BeautyShop(Salon(), 30, 4), Inbound.Beauty, reader => BeautyShopPacket.Read(reader, Client));
        Assert.That((hair.Mode, hair.Shop.ShopId, hair.SlotCount, hair.SavedStyles, hair.Items.Length), Is.EqualTo((0, 508, 30, 4, 2)));
        Assert.That((hair.Items[0].ItemId, hair.Items[0].RequireLevel, hair.Items[0].AchieveId, hair.Items[0].AchieveGrade, hair.Items[1].ItemId), Is.EqualTo((10200001, 20, 12, 3, 10200002)));
        Assert.That((hair.Shop.Payment.Type, hair.Shop.Payment.Amount), Is.EqualTo(((int) ShopCurrencyType.Meret, 170L)));

        BeautyColoringPacket dye = ReadAll(BeautyPacket.DyeShop(Salon()), Inbound.Beauty, reader => BeautyColoringPacket.Read(reader, Client));
        Assert.That((dye.Mode, dye.Shop.ShopId, dye.Shop.RecolorPayment.Amount), Is.EqualTo((1, 508, 170L)));

        BeautyStylePacket save = ReadAll(BeautyPacket.SaveShop(Salon()), Inbound.Beauty, reader => BeautyStylePacket.Read(reader, Client));
        Assert.That((save.Mode, save.Shop.ShopId), Is.EqualTo((2, 508)));
    }

    // A black market search names a basic stat by the server's own number.
    [TestCase(30)]
    [TestCase(1031)]
    [TestCase(10013)]
    public void BlackMarketStatKeys(int key) => Assert.That(BlackMarketHandler.ServerStatKey(key), Is.EqualTo(key));

    // The one recorded row: every seller of a design gets 75 of 100 merets, rounded down.
    [TestCase(0, 100, 75)]
    [TestCase(1000000, 333, 249)]
    public void DesignSellersShare(long salesTotal, long price, long expected) {
        Assert.That(UgcMarketRules.Profit(UgcMarketRules.CostRows, salesTotal, price), Is.EqualTo(expected));
    }

    // Recorded global shop heads: the field behind the returned voucher is the item tag of the shop's own voucher.
    [TestCase(505, 28, ItemTag.beauty_makeup, 20)]
    [TestCase(504, 17, ItemTag.beauty_hair, 17)]
    [TestCase(510, 20, ItemTag.None, 0)]
    public void BeautyShopVoucherTag(int shopId, int kmsNumber, ItemTag tag, int expected) {
        var shop = new BeautyShop(new BeautyShopMetadata(shopId, BeautyShopCategory.Hair, kmsNumber, BeautyCost, BeautyCost, false, false, 0, 20300037, tag, [], []), []);
        var writer = new ByteWriter();
        shop.WriteTo(writer);
        const int tagOffset = 1 + 4 + 4 + 4 + 1 + 4; // type, shop id, category, voucher, random, returned voucher
        Assert.That(BitConverter.ToInt32(writer.Buffer, tagOffset), Is.EqualTo(expected));
    }

    [TestCase(BeautyError.lack_currency, 2)]
    [TestCase(BeautyError.s_beauty_msg_error_color, 11)]
    [TestCase(BeautyError.s_beauty_msg_error_style_slot_max, 18)]
    public void BeautyErrorNumbers(BeautyError error, int number) {
        BeautyShopPacket read = ReadAll(BeautyPacket.Error(error), Inbound.Beauty, reader => BeautyShopPacket.Read(reader, Client));
        Assert.That((read.Mode, read.Result), Is.EqualTo((8, number)));
    }

    [Test]
    public void BeautyAnswers() {
        BeautyShopPacket voucher = ReadAll(BeautyPacket.Voucher(20300246, 1), Inbound.Beauty, reader => BeautyShopPacket.Read(reader, Client));
        Assert.That((voucher.Mode, voucher.ItemId, voucher.Count, voucher.ShowsItemNotice), Is.EqualTo((9, 20300246, 1, true)));
        BeautyShopPacket random = ReadAll(BeautyPacket.RandomHair(10200001, 10200002), Inbound.Beauty, reader => BeautyShopPacket.Read(reader, Client));
        Assert.That((random.Mode, random.OldItemId, random.NewItemId), Is.EqualTo((0xb, 10200001, 10200002)));
        BeautyShopPacket result = ReadAll(BeautyPacket.RandomHairResult(20300244, true), Inbound.Beauty, reader => BeautyShopPacket.Read(reader, Client));
        Assert.That((result.Mode, result.CouponId, result.Mailed), Is.EqualTo((0xc, 20300244, true)));
    }

    [Test]
    public void BeautySavedStyles() {
        Item Hair(long uid) => new(TestGameSession.Metadata(10200001)) { Uid = uid, CreationTime = 1700000000, Appearance = new HairAppearance(default, 0.5f) };

        BeautyStylePacket Style(ByteWriter packet) => ReadAll(packet, Inbound.Beauty, reader => BeautyStylePacket.Read(reader, Client));
        Assert.That(Style(BeautyPacket.StartList()).Mode, Is.EqualTo(0xd));
        Assert.That(Style(BeautyPacket.ListCount(2)).ExpectedStyles, Is.EqualTo(2));
        BeautyStylePacket list = Style(BeautyPacket.ListHair([Hair(31), Hair(32)]));
        Assert.That(list.Styles.Select(style => (style.Item.Id, style.Item.Uid)), Is.EqualTo(new[] { (10200001, 31L), (10200001, 32L) }));
        BeautyStylePacket saved = Style(BeautyPacket.SaveHair(Hair(31), Hair(33)));
        Assert.That((saved.Mode, saved.Uid, saved.NewUid), Is.EqualTo((0x10, 31L, 33L)));
        Assert.That(Style(BeautyPacket.SaveHair(Hair(31), Hair(33), true)).Mode, Is.EqualTo(0x11));
        Assert.That(Style(BeautyPacket.DeleteHair(31)).Uid, Is.EqualTo(31));
        Assert.That(Style(BeautyPacket.SaveSlots(5)).ExtendedSlots, Is.EqualTo(5));
        Assert.That(Style(BeautyPacket.ApplySavedHair()).Mode, Is.EqualTo(0x15));
    }

    private static MeretMarketBrowse Market(ByteWriter packet) => ReadAll(packet, Inbound.MeretMarket, reader => MeretMarketBrowse.Read(reader, Client));

    private static PremiumMarketItem Premium(int id, byte type = 0) => new(new MeretMarketItemMetadata(id, 0, type, string.Empty, default, 11300010 + id, 4, 3, 7, 1,
        MeretMarketItemSaleTag.None, MeretMarketCurrencyType.Meret, 100, 80, 0, 0, JobFilterFlag.None, false, 0, 0, 0, 0, false, false, false, "ban", 0, 0),
        TestGameSession.Metadata(11300010 + id)) { SalesCount = 6 };

    private static UgcMarketItem Design(long id) => new(TestGameSession.Metadata(11300100)) {
        Id = id, SalesCount = 2, Status = UgcMarketListingStatus.Active, ListingEndTime = 1700086400, PromotionEndTime = 1700000500, SellerAccountId = 11, SellerCharacterId = 12,
        Look = new UgcItemLook { Id = id, Name = "Coat", FileName = "file", Url = "item/ms2/01/11300100/file.m2u", Author = "Maker", AccountId = 11, CharacterId = 12, CreationTime = 1700000000 },
        Blueprint = new ItemBlueprint(), SellerCharacterName = "Maker", Description = "words", Tags = ["red", "coat"], Price = 450, TabId = 20100,
    };

    private static void IsPremium(MeratProduct product, int id) {
        Assert.That((product.Kind, product.Premium.Id, product.Premium.ItemId, (int) product.Premium.Grade, product.Premium.Quantity, product.Premium.Price, product.Premium.SalePrice),
            Is.EqualTo((product.Kind, id, 11300010 + id, 4, 3, 100L, 80L)));
    }

    private static void IsDesign(MeratProduct product, long id) {
        Assert.That((product.Ugc.Uid, product.Ugc.ItemId, product.Ugc.Price, product.Ugc.SalesCount, product.Ugc.SaleEnd, product.Ugc.Description, product.Ugc.Look.Url),
            Is.EqualTo((id, 11300100, 450L, 2, 1700086400L, "words", "item/ms2/01/11300100/file.m2u")));
    }

    [Test]
    public void MarketSearchPage() {
        PremiumMarketItem family = Premium(3);
        family.AdditionalQuantities = [Premium(4), Premium(5)];
        MeretMarketBrowse read = Market(MeretMarketPacket.LoadItems([Premium(1), family, Design(9001)], 40, 2));

        Assert.That((read.Mode, read.Products.Count), Is.EqualTo(((byte) 0x1b, 3)));
        IsPremium(read.Products[0], 1);
        IsPremium(read.Products[1], 3);
        Assert.That(read.Products[1].Premium.Subs.Select(sub => sub.Id), Is.EqualTo(new[] { 4, 5 }));
        IsDesign(read.Products[2], 9001);
    }

    // The global record has no block for the random sales (types 7 and 8) and no text behind the event.
    [TestCase((byte) 1)]
    [TestCase((byte) 3)]
    [TestCase((byte) 7)]
    [TestCase((byte) 8)]
    public void MarketProductTypes(byte type) {
        PremiumMarketItem item = Premium(1, type);
        if (type == 3) item.AdditionalQuantities = [Premium(4), Premium(5)];
        MeretMarketBrowse read = Market(MeretMarketPacket.LoadItems([item, Premium(2)], 2, 1));
        IsPremium(read.Products[0], 1);
        IsPremium(read.Products[1], 2);
    }

    [Test]
    public void MarketHomePage() {
        MeretMarketBrowse read = Market(MeretMarketPacket.FeaturedPremium(0, 1, 14, [Premium(1), Premium(2)]));
        Assert.That((read.Mode, read.Page), Is.EqualTo(((byte) 0x65, 0)));
        MeratProduct[] shown = read.Products.Where(product => product != null).ToArray();
        IsPremium(shown[0], 1);
        IsPremium(shown[1], 2);

        MeretMarketBrowse other = Market(MeretMarketPacket.FeaturedPremium(2, 1, 14, [Premium(1)]));
        IsPremium(other.Products.First(product => product != null), 1);

        MeretMarketBrowse designs = Market(MeretMarketPacket.FeaturedUgc([Design(9001)], [Design(9002), Design(9003)]));
        Assert.That(designs.Products.Where(product => product != null).Select(product => product.Ugc.Uid), Is.EquivalentTo(new[] { 9001L, 9002L, 9003L }));
    }

    [Test]
    public void MarketLists() {
        IsPremium(Market(MeretMarketPacket.PremiumById([Premium(1)])).Products[0], 1);
        IsDesign(Market(MeretMarketPacket.UgcById([Design(9001)])).Products[0], 9001);
        IsDesign(Market(MeretMarketPacket.LoadBlueprints([Design(9001)], 1, 12, 1)).Products[0], 9001);
        MeretMarketBrowse own = Market(MeretMarketPacket.LoadPersonalListings([Design(9001), Design(9002)], 77));
        Assert.That((own.SalesTotal, own.Products.Count), Is.EqualTo((77L, 2)));
        IsDesign(own.Products[1], 9002);
        Market(MeretMarketPacket.ListItem(Design(9001)));
        Market(MeretMarketPacket.RemoveListing(9001));
        Market(MeretMarketPacket.RelistItem(Design(9001)));
        Market(MeretMarketPacket.FreeRelist(Design(9001)));
        Market(MeretMarketPacket.CollectProfit(5, 400));
        Market(MeretMarketPacket.UpdateProfit(400));
        Market(MeretMarketPacket.UpdateExpiration(Design(9001)));
        Market(MeretMarketPacket.LoadSales([]));
        Market(MeretMarketPacket.SaleSettings(5));
        Market(MeretMarketPacket.AdProducts());
        Market(MeretMarketPacket.LoadDesigners([]));
    }

    // From 0x8d on the global codes are one lower, from 0xa4 on four lower.
    [TestCase(0x68, 0x68)]
    [TestCase(MeretMarketError.AlreadySale, 0x8d)]
    [TestCase(MeretMarketError.DisableUgcItem, 0x99)]
    [TestCase(MeretMarketError.CollectFailed, 0xb8)]
    public void MarketErrorNumbers(int error, int number) {
        MeratMarketError read = Market(MeretMarketPacket.Error(1, error, 3, 9001, 6, true)).Error;
        Assert.That((read.Kind, read.ShownCode, read.Code, read.Key, read.Value, read.BlueprintDialog), Is.EqualTo(((byte) 1, number, error, new MeratKey(3, 9001), 6L, (byte) 1)));
    }

    [Test]
    public void MarketPurchaseAnswers() {
        MeretMarketBrowse bought = Market(MeretMarketPacket.Purchase(4, 1, 5, 66, 2, 1, 0, 800, 3, 0, true, "Friend", "for you", 0x11));
        Assert.That(bought.Buy, Is.Not.Null);
        Market(MeretMarketPacket.FailPurchase(4, 1, 5, 66, 2, 1, 0, 800, 3, 0, MeretMarketError.DisableUgcItem, true, "Friend", "for you", 0x11));
    }

    [Test]
    public void MarketRandomSales_AreNotSent() {
        Assert.That(WireNumbers.ForGms2(MeretMarketPacket.RandomCouponPick(1, default!).ToArray()), Is.Null);
    }

    private static BlackMarketMessage BlackMarket(ByteWriter packet) => ReadAll(packet, Inbound.BlackMarket, reader => BlackMarketMessage.Read(reader, Client));

    [Test]
    public void BlackMarketLists() {
        var listing = new BlackMarketListing(Gear()) { Id = 42, CreationTime = 1700000000, ExpiryTime = 1700086400, Price = 9000, AccountId = 11, CharacterId = 12 };
        void IsListing(BlackMarketProduct read) {
            Assert.That((read.Id, read.ListedTime, read.ExpireTime, read.Count, read.UnitPrice, read.ItemId, (int) read.Rarity, read.SellerAccountId),
                Is.EqualTo((42L, 1700000000L, 1700086400L, 6, 9000L, GearId, 4, 11L)));
            Assert.That((read.Item.Id, read.Item.Enchant.Level, read.Item.Socket.MaxSlot), Is.EqualTo((GearId, 7, (byte) 3)));
        }

        var own = (BlackMarketMessage.OwnList) BlackMarket(BlackMarketPacket.MyListings([listing, listing]));
        Assert.That(own.Products, Has.Count.EqualTo(2));
        IsListing(own.Products[1]);
        IsListing(((BlackMarketMessage.OwnAdded) BlackMarket(BlackMarketPacket.Add(listing))).Product);
        var found = (BlackMarketMessage.SearchResult) BlackMarket(BlackMarketPacket.Search([listing, listing]));
        IsListing(found.Products[1]);
    }

    [Test]
    public void BlackMarketAnswers() {
        Assert.That(BlackMarket(BlackMarketPacket.Error(BlackMarketError.s_err_lack_meso, 2, 42, 3, 4)),
            Is.EqualTo(new BlackMarketMessage.Error(2, 22, 42, 3, 4)).Using<BlackMarketMessage, BlackMarketMessage.Error>((read, wanted) => read.Equals(wanted with { Mode = read.Mode })));
        var removed = (BlackMarketMessage.OwnRemoved) BlackMarket(BlackMarketPacket.Remove(42));
        Assert.That(removed.Id, Is.EqualTo(42));
        var bought = (BlackMarketMessage.Bought) BlackMarket(BlackMarketPacket.Purchase(42, 5));
        Assert.That((bought.Id, bought.Count), Is.EqualTo((42L, 5)));
        Assert.That(BlackMarket(BlackMarketPacket.PurchaseResponse()), Is.InstanceOf<BlackMarketMessage.Sold>());
        var price = (BlackMarketMessage.ReferencePrice) BlackMarket(BlackMarketPacket.Preview(GearId, 4, 120));
        Assert.That((price.ItemId, price.Rarity, price.Price), Is.EqualTo((GearId, 4, 120L)));
        Assert.That(BlackMarket(BlackMarketPacket.Open()), Is.InstanceOf<BlackMarketMessage.Open>());
    }

    private static TradeMessage Trade(ByteWriter packet) => ReadAll(packet, Inbound.Trade, reader => TradeMessage.Read(reader, Client));

    [Test]
    public void TradeWindow() {
        TradeMessage added = Trade(TradePacket.AddItem(true, Gear()));
        Assert.That((added.Code, added.Flag, added.Id, added.TradeSlot, added.Item.Id, added.Item.Amount, added.Item.Enchant.Level), Is.EqualTo(((byte) 8, (byte) 1, 8001L, 12, GearId, 6, 7)));
        TradeMessage error = Trade(TradePacket.Error(TradeError.s_trade_error_meso, "Other", 5, 60));
        Assert.That((error.Code, (int) error.Flag, error.Name), Is.EqualTo(((byte) 1, (int) TradeError.s_trade_error_meso, "Other")));
        Assert.That(Trade(TradePacket.Acknowledge()).Code, Is.EqualTo(2));
        Assert.That(Trade(TradePacket.Decline("Other")).Name, Is.EqualTo("Other"));
        Assert.That(Trade(TradePacket.StartTrade(12)).Id, Is.EqualTo(12));
        Assert.That(Trade(TradePacket.EndTrade(true)).Flag, Is.EqualTo(1));
        TradeMessage removed = Trade(TradePacket.RemoveItem(false, 2, 8001));
        Assert.That((removed.Flag, removed.TradeSlot, removed.Id), Is.EqualTo(((byte) 0, 2, 8001L)));
        TradeMessage mesos = Trade(TradePacket.SetMesos(true, 5000));
        Assert.That((mesos.Flag, mesos.Meso), Is.EqualTo(((byte) 1, 5000L)));
        Trade(TradePacket.Finalize(true));
        Trade(TradePacket.UnFinalize(true));
        Trade(TradePacket.Complete(true));
        Trade(TradePacket.AlreadyRequest());
    }

    // An advert's design: the upload block of the global client has no path (R11).
    [Test]
    public void BannerDesign() {
        DateTime hour = DateTime.Now;
        var slot = new BannerSlot(1, hour.Year * 10000 + hour.Month * 100 + hour.Day, hour.Hour) {
            Id = 5, OwnerId = 12, Active = true,
            Template = new UgcItemLook { Id = 71, Url = "banner/ms2/1/71.m2u", Author = "Maker", AccountId = 11, CharacterId = 12 },
        };
        var banner = new UgcBanner(1, 2000062, [slot]);

        UgcMessage read = ReadAll(UgcPacket.ActivateBanner(banner), Inbound.Ugc, reader => UgcMessage.Read(reader, Client));
        UgcRegistBanner design = ((UgcBannerRegistration) read).Banner;
        Assert.That((design.AccountId, design.CharacterId, design.CharacterName, design.UploadUid, design.BannerId, design.Url), Is.EqualTo((11L, 12L, "Maker", 71L, 1L, "banner/ms2/1/71.m2u")));
    }

    [Test]
    public void ShopRequests() {
        ByteReader buy = Request(new ShopBuyRequest(35, 3, 0), RecvOp.Shop);
        Assert.That((buy.ReadByte(), buy.ReadInt(), buy.ReadInt(), buy.Available), Is.EqualTo(((byte) 4, 35, 3, 0)));
    }

    // A new item (mode 3), a changed one (5) and a skin color (6), in the lengths the global client was recorded with.
    [Test]
    public void BeautyRequests() {
        ByteReader face = Received(Convert.FromHexString("2300030001882A9D00F8F37EFFA59959FF644909FF0E00000003000000"), RecvOp.Beauty);
        Assert.That(face.ReadByte(), Is.EqualTo(3));
        Assert.That(BeautyRules.ReadCreate(face), Is.EqualTo(((byte) 0, true, 10300040, 0L)));
        Assert.That(face.ReadClass<ItemAppearance>().Color.Index, Is.EqualTo(14));
        Assert.That(face.Available, Is.Zero);

        ByteReader hair = Received(Convert.FromHexString("2300030000B7B19E002F2FAAFFDB854CFF131360FF00000000040000000000213E00000E3D3333B33E920A0640"), RecvOp.Beauty);
        hair.ReadByte();
        Assert.That(BeautyRules.ReadCreate(hair), Is.EqualTo(((byte) 0, false, 10400183, 0L)));
    }

    // One worn item and a hat dyed at once: 48 bytes for an item, the hat's placement more.
    [Test]
    public void BeautyDyeRequest() {
        const string Head = "01" + "00" + "00" + "00" + "00000000" + "0000000000000000";
        const string Colors = "DEE6EAFF" + "00000000" + "C9C7DBFF" + "4F000000" + "00E1F505";
        ByteReader dye = Received(Convert.FromHexString("23001601" + Head + "0700000000000000" + "2844BCAC" + Colors), RecvOp.Beauty);
        Assert.That((dye.ReadByte(), dye.ReadByte()), Is.EqualTo(((byte) 22, (byte) 1)));
        Assert.That(BeautyRules.ReadDyeHead(dye), Is.EqualTo((false, 7L, unchecked((int) 0xACBC4428))));
        BeautyRules.ReadDyeColors(dye, cap: false);
        Assert.That(dye.Available, Is.Zero);
    }

    // The buy record as the global client sends it, 57 bytes with the mode, two empty texts among them.
    [Test]
    public void MarketBuyRequest() {
        ByteReader buy = Request(new MeretMarketBuyRequest(new MeretMarketBuy { Kind = 1, PremiumId = 140300109, Quantity = 1, Receiver = "", Message = "", Price = 5 }), RecvOp.MeretMarket);
        Assert.That(buy.Available, Is.EqualTo(57));
    }
}
