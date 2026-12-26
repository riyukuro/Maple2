using System;
using System.Collections.Generic;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Ms2.Net;
using Ms2.Net.Packets;
using Ms2.Net.Wire;
using ReadExchange = Ms2.Net.Packets.ItemExchangePacket;
using ReadPremium = Ms2.Net.Packets.PremiumClub;
using ItemExchangeScroll = Maple2.Server.Game.PacketHandlers.ItemExchangeScroll;

namespace Maple2.Server.Tests.Global;

// Every request of the shop windows goes through the server's own handler and must be read to its last byte. What the
// handler does with it needs a world or a filled shop and has its own tests; an exception after the read is no failure here.
public partial class ClientReaderTests {
    private static TestGameSession ShopSession() {
        var test = new TestGameSession(new DbContextOptionsBuilder().UseInMemoryDatabase(nameof(ShopSession))
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        test.Start();
        test.EnterMap(TestGameSession.Map(1));
        return test;
    }

    private static PacketHandler<GameSession> ShopHandlerOf(TestGameSession test, RecvOp op) => op switch {
        RecvOp.Trade => new TradeHandler(),
        RecvOp.BlackMarket => new BlackMarketHandler { TableMetadata = test.TableMetadata, World = null! },
        RecvOp.MeretMarket => new MeretMarketHandler { TableMetadata = test.TableMetadata, ServerTableMetadata = test.ServerTableMetadata, BanWordStorage = TestGameSession.BanWords() },
        RecvOp.SystemShop => new SystemShopHandler { ServerTableMetadata = test.ServerTableMetadata },
        RecvOp.Shop => new ShopHandler { GameStorage = test.Storage },
        RecvOp.PcBangBonus => new PcBangHandler(),
        RecvOp.PremiumClub => new PremiumClubHandler { ItemMetadata = test.Session.ItemMetadata, TableMetadata = test.TableMetadata },
        RecvOp.ItemExchangeScroll => new ItemExchangeScroll { ItemMetadata = test.Session.ItemMetadata, TableMetadata = test.TableMetadata },
        RecvOp.Beauty => new BeautyHandler { ItemMetadata = test.Session.ItemMetadata, TableMetadata = test.TableMetadata, NpcMetadata = null!, ServerTableMetadata = test.ServerTableMetadata },
        RecvOp.Ugc => new UgcHandler { WebStorage = null!, ItemMetadata = test.Session.ItemMetadata, TableMetadata = test.TableMetadata, World = null! },
        _ => throw new ArgumentOutOfRangeException(nameof(op)),
    };

    private static void ReadsAll(TestGameSession test, RecvOp op, ByteReader request, string name) {
        int length = request.Available;
        Assert.That(length, Is.GreaterThan(0), name);
        PacketHandler<GameSession> handler = ShopHandlerOf(test, op);
        Assert.That(handler.OpCode, Is.EqualTo(op));
        string fault = "";
        try {
            handler.Handle(test.Session, request);
        } catch (Exception ex) {
            // The side effect in a session without a game server, not the read.
            fault = $", stopped by {ex}";
        }
        Assert.That(request.Available, Is.Zero, $"{name}: bytes left of {length}{fault}");
    }

    private static IEnumerable<TestCaseData> ShopWindowRequests() {
        TestCaseData Case(RecvOp op, string name, IOutPacket packet) => new TestCaseData(op, packet).SetName($"ShopWindowRequest_{op}_{name}");
        var condition = new MeratSearchCond(1, 2, 3, 4, "hat", 1, 1, 0, 0, 0x12);
        var product = new MeratAddProduct(1, 2, true, "name", "text", 300);
        var head = new UgcUploadHead(6, 1, 11, 12, 13, "name", 1, "");

        yield return Case(RecvOp.Shop, "Sell", new ShopSellRequest(5, 1));
        yield return Case(RecvOp.Shop, "BuyBack", new ShopRepurchaseRequest(3));

        yield return Case(RecvOp.BlackMarket, "MyListings", new BlackMarketOwnListRequest());
        yield return Case(RecvOp.BlackMarket, "Register", new BlackMarketRegisterRequest(5, 1000000, 10));
        yield return Case(RecvOp.BlackMarket, "Cancel", new BlackMarketCancelRequest(5));
        yield return Case(RecvOp.BlackMarket, "Search", new BlackMarketSearchRequest(new BlackMarketSearch { MajorCategory = 30000, MinorCategory = 99999, Name = "White", Page = 1, Sort = 21 }));
        yield return Case(RecvOp.BlackMarket, "Buy", new BlackMarketBuyRequest(5, 1));
        yield return Case(RecvOp.BlackMarket, "Preview", new BlackMarketReferencePriceRequest(20000001, 1));

        yield return Case(RecvOp.Trade, "Ask", TradeRequest.Ask(9));
        yield return Case(RecvOp.Trade, "Shown", TradeRequest.Shown(9));
        yield return Case(RecvOp.Trade, "Accept", TradeRequest.Answer(9, true));
        yield return Case(RecvOp.Trade, "Decline", TradeRequest.Answer(9, false));
        yield return Case(RecvOp.Trade, "Close", TradeRequest.Close());
        yield return Case(RecvOp.Trade, "Lock", TradeRequest.Lock());
        yield return Case(RecvOp.Trade, "Confirm", TradeRequest.Confirm());
        yield return Case(RecvOp.Trade, "Busy", TradeRequest.Busy(9));
        yield return Case(RecvOp.Trade, "AddItem", new TradeRequest(8, 5, 2, 3));
        yield return Case(RecvOp.Trade, "RemoveItem", new TradeRequest(9, 5, 0, 3));
        yield return Case(RecvOp.Trade, "Mesos", new TradeRequest(10, 1000));

        yield return Case(RecvOp.SystemShop, "FromItem", new SystemShopCoinRequest(22200434));
        foreach (byte type in new byte[] { 3, 4, 6, 7, 9 }) {
            yield return Case(RecvOp.SystemShop, $"Type{type}", new SystemShopRequest(type, 1));
        }

        yield return Case(RecvOp.PremiumClub, "Claimed", PremiumClubRequest.LoadClaimedItems());
        yield return Case(RecvOp.PremiumClub, "Claim", PremiumClubRequest.ClaimItem(301));
        yield return Case(RecvOp.PremiumClub, "Goods", PremiumClubRequest.LoadGoods());
        yield return Case(RecvOp.PremiumClub, "BuyGoods", PremiumClubRequest.PurchaseGoods(1));

        yield return Case(RecvOp.ItemExchangeScroll, "Target", new ItemExchangeTargetRequest(5, 6));
        yield return Case(RecvOp.ItemExchangeScroll, "Exchange", new ItemExchangeScrollRequest(5, 0, 1));

        yield return Case(RecvOp.PcBangBonus, "Show", new PcBangBonusRequest(0, true));
        yield return Case(RecvOp.PcBangBonus, "Play", new PcBangBonusRequest(1, RowIndex: 2));
        yield return Case(RecvOp.PcBangBonus, "Gift", new PcBangBonusRequest(2, GiftId: 3));

        foreach (byte mode in new byte[] { 0x0b, 0x0c, 0x16, 0x66, 0x67, 0x6b }) {
            yield return Case(RecvOp.MeretMarket, $"Mode{mode}", new MeretMarketModeRequest(mode));
        }
        foreach (byte mode in new byte[] { 0x13, 0x14, 0x17, 0x18, 0x19 }) {
            yield return Case(RecvOp.MeretMarket, $"Mode{mode}", new MeretMarketIdRequest(mode, 5));
        }
        yield return Case(RecvOp.MeretMarket, "Home", new MeretMarketTabRequest(0, 10));
        yield return Case(RecvOp.MeretMarket, "ListDesign", new MeretMarketAddProductRequest(product));
        yield return Case(RecvOp.MeretMarket, "ListDesignAgain", new MeretMarketResaleRequest(product));
        yield return Case(RecvOp.MeretMarket, "RemoveDesign", new MeretMarketProductRequest(0x0e, new MeratKey(0, 5), 6));
        yield return Case(RecvOp.MeretMarket, "ForgetDesign", new MeretMarketProductRequest(0x0f, new MeratKey(0, 5), 6));
        yield return Case(RecvOp.MeretMarket, "Search", new MeretMarketSearchRequest(condition));
        yield return Case(RecvOp.MeretMarket, "Find", new MeretMarketFindRequest(true, 5, false));
        yield return Case(RecvOp.MeretMarket, "PremiumIds", new MeretMarketPremiumIdsRequest([1]));
        yield return Case(RecvOp.MeretMarket, "DesignIds", new MeretMarketUgcIdsRequest([1, 2, 3]));

        yield return Case(RecvOp.Beauty, "Open", new BeautyEnterRequest(11000001, 2));
        yield return Case(RecvOp.Beauty, "OpenWithItem", new BeautyOpenRequest(5));
        yield return Case(RecvOp.Beauty, "SkinColor", new BeautyColorsRequest(0, 1, 2, 0));
        yield return Case(RecvOp.Beauty, "List", new BeautyListRequest(2));
        yield return Case(RecvOp.Beauty, "SaveStyle", new BeautySaveStyleRequest(5, false));
        yield return Case(RecvOp.Beauty, "SaveNewStyle", new BeautySaveStyleRequest(5, true));
        yield return Case(RecvOp.Beauty, "DeleteStyle", new BeautyDeleteStyleRequest(5, 1));
        yield return Case(RecvOp.Beauty, "MoreStyles", new BeautyExtendStylesRequest());
        yield return Case(RecvOp.Beauty, "ApplyStyle", new BeautyApplyStyleRequest(5, 1));

        yield return Case(RecvOp.Ugc, "Confirm", new UgcConfirmRequest(head));
        yield return Case(RecvOp.Ugc, "Item", new UgcItemUploadRequest(5, head with { Kind = 1 }, 5, 11300000, 1, "name", 1, 0, false));
    }

    [TestCaseSource(nameof(ShopWindowRequests))]
    public void ShopWindowRequest(RecvOp op, IOutPacket packet) {
        TestGameSession test = ShopSession();
        ReadsAll(test, op, packet is IProfileOutPacket differing ? Request(differing, op) : Request(packet, op), packet.ToString()!);
    }

    // The same from the global client itself, the ids made up.
    [TestCase(RecvOp.Shop, "2800" + "03" + "03000000")]
    [TestCase(RecvOp.Shop, "2800" + "04" + "E2A50600" + "01000000")]
    [TestCase(RecvOp.Shop, "2800" + "05" + "0700000000000000" + "01000000")]
    [TestCase(RecvOp.BlackMarket, "6000" + "02" + "0700000000000000" + "40420F0000000000" + "0A000000")]
    [TestCase(RecvOp.BlackMarket, "6000" + "05" + "0700000000000000" + "01000000")]
    [TestCase(RecvOp.BlackMarket, "6000" + "08" + "182D3101" + "01000000")]
    [TestCase(RecvOp.MeretMarket, "3A00" + "1B" + "64000000" + "02" + "02000000" + "04" + "0000" + "01000000" + "01000000" + "00" + "00" + "12")]
    [TestCase(RecvOp.MeretMarket, "3A00" + "65" + "00" + "0A")]
    [TestCase(RecvOp.SystemShop, "6600" + "0A" + "01" + "B2C25201")]
    [TestCase(RecvOp.PremiumClub, "8F00" + "01")]
    [TestCase(RecvOp.PremiumClub, "8F00" + "02" + "2D010000")]
    [TestCase(RecvOp.ItemExchangeScroll, "9C00" + "01" + "0700000000000000" + "0000000000000000" + "01000000")]
    public void ShopWindowRequest_OfTheGlobalClient(RecvOp op, string bytes) {
        TestGameSession test = ShopSession();
        ReadsAll(test, op, Received(Convert.FromHexString(bytes), op), bytes);
    }

    [Test]
    public void PremiumClubAnswers() {
        ReadPremium Read(ByteWriter packet) => ReadAll(packet, Inbound.PremiumClub, reader => ReadPremium.Read(reader, Client));

        ReadPremium time = Read(PremiumCubPacket.Activate(77, 1800000000));
        Assert.That((time.HasPlayerId, time.PlayerId, time.EndTime), Is.EqualTo((true, 77, 1800000000L)));
        Assert.That(Read(PremiumCubPacket.LoadItems([301, 302])).BenefitIds, Is.EqualTo(new[] { 301, 302 }));
        Assert.That(Read(PremiumCubPacket.ClaimItem(303)).BenefitIds, Is.EqualTo(new[] { 303 }));
        Assert.That(Read(PremiumCubPacket.LoadPackages([(4, 1), (5, 0)])).Goods, Is.EqualTo(new[] { (4, 1), (5, 0) }));
        Assert.That(Read(PremiumCubPacket.PurchasePackage(4)).PurchasedGoodsId, Is.EqualTo(4));
    }

    [Test]
    public void ItemExchangeAnswers() {
        ReadExchange Read(ByteWriter packet) => ReadAll(packet, Inbound.ItemExchange, ReadExchange.Read);

        ReadExchange target = Read(ItemExchangeScrollPacket.SetTarget(5, 6, [new ItemComponent(20000001, -1, 3, ItemTag.None)]));
        Assert.That((target.ScrollUid, target.TargetUid), Is.EqualTo((5L, 6L)));
        Assert.That(target.Ingredients, Is.EqualTo(new[] { new ExchangeIngredient(20000001, 0, 3) }));
        Assert.That(Read(ItemExchangeScrollPacket.Error(ItemExchangeScrollError.s_itemslot_exchange_ok)).Result, Is.Zero);
        Assert.That(Read(ItemExchangeScrollPacket.RefreshIngredients()).Kind, Is.EqualTo(3));
    }

    // The global client is told how many gifts were received, not which.
    [Test]
    public void PcBangAnswers() {
        PcBangBonus Read(ByteWriter packet) => ReadAll(packet, Inbound.PcBangBonus, reader => PcBangBonus.Read(reader, Client));

        PcBangBonus info = Read(PcBangPacket.Info(1, 500, 60000, 0b11, 70000001, [], [], true));
        Assert.That((info.Grade, info.StartTick, info.PlayTimeMs, info.BuffId, info.Show), Is.EqualTo(((byte) 1, 500, 60000, 70000001, true)));
        Assert.That(info.ReceivedBits, Is.EqualTo(0b11));
        PcBangBonus played = Read(PcBangPacket.Played(2, 0b111));
        Assert.That((played.PlayedIndex, played.ReceivedBits), Is.EqualTo(((byte) 2, (byte) 0b111)));
        Assert.That(Read(PcBangPacket.Reward(8)).RewardGiftId, Is.EqualTo(8));
        PcBangBonus status = Read(PcBangPacket.Status(1, 600, 1000, 0b1));
        Assert.That((status.StartTick, status.PlayTimeMs, status.ReceivedBits), Is.EqualTo((600, 1000, (byte) 1)));
        Assert.That(Read(PcBangPacket.Notice(PcBangPacket.NoticeCode.Tutorial)).NoticeCode, Is.EqualTo(4));
    }
}
