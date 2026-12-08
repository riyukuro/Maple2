using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The test cash shop catalog (Target.CashTestCatalog, off by default): the window's list, balance, buy (2) and gift (3).
// Off, the cash shop answers as before: no products and a balance of 0, and a buy or a gift sends nothing and takes nothing.
// NonParallelizable: the tests switch Target.CashTestCatalog and use the catalog's stock, both static.
[NonParallelizable]
public class CashTestCatalogTests {
    private const int OtherAccount = 987654;
    private const string Friend = "friend";

    // The command bytes and the codes the client maps to each message (cashinventorybag.cpp:304-961, commonstringtable.cpp:4272-4324).
    private const byte BuyCommand = 2;
    private const byte GiftCommand = 3;
    private const int PurchaseUnknown = 0;     // 0xa7c purchase_unknown / 0xa9b gift_unknown
    private const int SoldOut = 3;             // 0xa7d purchase_total_sale_count_over
    private const int BuyLimitOver = 4;        // 0xa7e purchase_sale_count_over / 0xa9c gift_sale_count_over
    private const int LackBalance = 0x2f08;    // 0xa88 purchase_lack_balance
    private const int NotGiftable = 0x1a;      // 0xa80 purchase_invalid_gift_product
    private const int InvalidGiftName = 0x67;  // 0xa6d invalid_gift_name
    private const int SameAccount = 0x68;      // 0xa6e same_account
    private const int NoEmptySlot = 0x69;      // 0xa6f no_empty_slot
    private const int NotPurchaseDate = 0x6a;  // 0xa71 not_purchase_date
    private const int NullProduct = 0x6d;      // 0xa74 null_cash_product_data

    private TestGameSession test = null!;
    private CashHandler handler = null!;
    private GameSession session => test.Session;
    // The wallet row as the test started: a refused buy or gift writes nothing.
    private long storedAtStart;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        foreach (int itemId in CashTestCatalog.Products.Select(product => product.ItemId).Distinct()) {
            test.Register(TestGameSession.Metadata(itemId, slotMax: 10));
        }
        test.Start();
        handler = new CashHandler();
        session.Currency.Meret = 100_000;
        CashTestCatalog.ResetStock();
        storedAtStart = StoredMeret();
        test.TakeSent();
    }

    [TearDown]
    public void TearDown() {
        Target.CashTestCatalog = false;
        CashTestCatalog.ResetStock();
    }

    private void Send(byte command, Action<ByteWriter>? body = null) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            body?.Invoke(writer);
        }));
    }

    private void Buy(int productId, int quantity = 1) => Send(2, writer => {
        writer.WriteInt(productId);
        writer.WriteInt(quantity);
    });

    private void Gift(int productId, int quantity, string receiver, string message = "hi") => Send(3, writer => {
        writer.WriteInt(productId);
        writer.WriteInt(quantity);
        writer.WriteUnicodeString(receiver);
        writer.WriteUnicodeString(message);
    });

    private static string Hex(ByteWriter writer) => Convert.ToHexString(writer.ToArray());
    // The cash shop packets sent since the last call (a buy also sends the bag and wallet packets, which are not looked at here).
    private List<string> Sent() => Cash(test.TakeSent()).Select(Convert.ToHexString).ToList();

    private static List<byte[]> Cash(IEnumerable<byte[]> packets) => packets.Where(packet => BitConverter.ToUInt16(packet, 0) == (ushort) SendOp.Cash).ToList();

    private int BagCount(int itemId) => session.Item.Inventory.Filter(item => item.Id == itemId).Sum(item => item.Amount);

    private long StoredMeret() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.Account.AsNoTracking().Single(row => row.Id == test.AccountId).Currency.Meret;
    }

    private int StoredCashInventoryRows(long? accountId = null) {
        long owner = accountId ?? test.AccountId;
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.CashInventory.AsNoTracking().Count(row => row.AccountId == owner);
    }

    private int StoredCashInventoryQuantity(int productId, long? accountId = null) {
        long owner = accountId ?? test.AccountId;
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.CashInventory.AsNoTracking().Where(row => row.AccountId == owner && row.ProductId == productId).Sum(row => row.Quantity);
    }

    private int StoredItemRows() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.Item.AsNoTracking().Count(row => row.OwnerId == test.CharacterId);
    }

    private long MakeFriend(long accountId = OtherAccount) {
        using GameStorage.Request db = test.Storage.Context();
        var friend = new Character { AccountId = accountId, Name = Friend, Mastery = new Mastery() };
        friend.ReturnMaps.Push(2000062);
        return db.CreateCharacter(friend)!.Id;
    }

    private int FriendMail(long friendId) {
        using GameStorage.Request db = test.Storage.Context();
        return db.GetAllMail(friendId).Count;
    }

    private void FillBag() {
        var tabs = (Dictionary<InventoryType, ItemCollection>) typeof(Maple2.Server.Game.Manager.Items.InventoryManager)
            .GetField("tabs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session.Item.Inventory)!;
        InventoryType type = new Item(TestGameSession.Metadata(CashTestCatalog.Products[0].ItemId), 1, 1).Inventory;
        tabs[type] = new ItemCollection(0);
    }

    // ---- off: the cash shop is unchanged ----

    [Test]
    public void Off_ListsNoProductsAndShowsNoBalance() {
        Send(0);
        Send(1);

        Assert.That(Sent(), Is.EqualTo(new[] { Hex(CashPacket.Products()), Hex(CashPacket.Balance(0)) }));
    }

    [TestCase(2)]
    [TestCase(3)]
    [TestCase(4)]
    [TestCase(6)]
    [TestCase(7)]
    public void Off_BuyGiftRefundAndPickupSendNothingAndTakeNothing(int command) {
        MakeFriend();
        Send((byte) command, writer => {
            writer.WriteInt(1);
            writer.WriteInt(1);
            writer.WriteUnicodeString(Friend);
            writer.WriteUnicodeString("hi");
        });

        Assert.Multiple(() => {
            Assert.That(Sent(), Is.Empty);
            Assert.That(session.Currency.Meret, Is.EqualTo(100_000));
            Assert.That(BagCount(CashTestCatalog.Products[0].ItemId), Is.Zero);
            Assert.That(StoredItemRows(), Is.Zero);
        });
    }

    [Test]
    public void Off_PageRequestStillAnswersAnEmptyPage() {
        Send(5, writer => writer.WriteInt(1));

        Assert.That(Sent(), Is.EqualTo(new[] { Hex(CashPacket.Inventory(1)) }));
    }

    // ---- the data ----

    // The three tabs hold 5, 6 and 6 products at most on sale; each (page, slot) is one product and each id is unique.
    [Test]
    public void Catalog_FitsTheWindow() {
        IReadOnlyList<CashProduct> products = CashTestCatalog.Products;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.Multiple(() => {
            Assert.That(products.Select(product => product.Id), Is.Unique);
            Assert.That(products.Select(product => (product.Page, product.Slot)), Is.Unique);
            Assert.That(products.Select(product => product.Page).Distinct().Order(), Is.EqualTo(new[] { 1, 2, 3 }));
            foreach (IGrouping<int, CashProduct> page in products.Where(product => CashTestCatalog.OnSale(product, now)).GroupBy(product => product.Page)) {
                Assert.That(page.Count(), Is.LessThanOrEqualTo(page.Key == 1 ? 5 : 6), $"page {page.Key}");
            }
        });
    }

    [Test]
    public void Catalog_PricesAreMeretsAboveZeroAndSaleNeverAboveList() {
        Assert.Multiple(() => {
            foreach (CashProduct product in CashTestCatalog.Products) {
                Assert.That(product.SalePrice, Is.GreaterThan(0), $"{product.Id}");
                Assert.That(product.SalePrice, Is.LessThanOrEqualTo(product.Price), $"{product.Id}");
                Assert.That(product.End, Is.GreaterThan(product.Start), $"{product.Id}");
                Assert.That(product.ItemId, Is.GreaterThan(0), $"{product.Id}");
            }
        });
    }

    // Every case the window branches on appears at least once.
    [Test]
    public void Catalog_HoldsEveryCase() {
        IReadOnlyList<CashProduct> products = CashTestCatalog.Products;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.Multiple(() => {
            Assert.That(products.Any(product => product.SalePrice < product.Price && CashTestCatalog.OnSale(product, now)), "sale price");
            Assert.That(products.Any(product => product.SaleTag != 0), "sale tag");
            Assert.That(products.Any(product => product.LimitType == 3 && CashTestCatalog.Remaining(product) > 0), "limited stock");
            Assert.That(products.Any(product => product.LimitType == 3 && CashTestCatalog.Remaining(product) == 0), "sold out");
            Assert.That(products.Any(product => product.GiftAllowed), "gift allowed");
            Assert.That(products.Any(product => !product.GiftAllowed), "gift refused");
            Assert.That(products.Any(product => !product.Refundable), "not refundable");
            Assert.That(products.Any(product => product.Start > now), "not on sale yet");
            Assert.That(products.Any(product => product.End <= now), "sale over");
        });
    }

    // ---- on ----

    [Test]
    public void On_ListsTheCatalogAndTheMeretBalance() {
        Target.CashTestCatalog = true;
        Send(0);
        Send(1);

        Assert.That(Sent(), Is.EqualTo(new[] {
            Hex(CashPacket.BuyLimitHistory([])),
            Hex(CashPacket.Products(CashTestCatalog.Products)),
            Hex(CashPacket.Balance(100_000)),
        }));
    }

    [Test]
    public void On_BalanceAboveAnIntIsClamped() {
        Target.CashTestCatalog = true;
        session.Currency.Meret = long.MaxValue;
        test.TakeSent();
        Send(1);

        Assert.That(Sent(), Is.EqualTo(new[] { Hex(CashPacket.Balance(int.MaxValue)) }));
        // The clamp is only what the window is shown: the wallet keeps its value, and a buy takes from it.
        Assert.That(session.Currency.Meret, Is.EqualTo(long.MaxValue));
        Buy(1);
        Assert.That(session.Currency.Meret, Is.EqualTo(long.MaxValue - CashTestCatalog.Find(1)!.SalePrice));
    }

    [Test]
    public void On_Buy_TakesTheMeretsAndRecordsCashInventoryRow() {
        Target.CashTestCatalog = true;
        CashProduct product = CashTestCatalog.Find(2)!;

        Buy(product.Id);

        List<byte[]> sent = Cash(test.TakeSent());
        var reader = new ByteReader(sent[0], 0);
        reader.ReadShort();
        Assert.Multiple(() => {
            Assert.That(sent, Has.Count.EqualTo(3));
            Assert.That(reader.ReadByte(), Is.EqualTo(2));
            Assert.That(reader.ReadInt(), Is.EqualTo(1));
            int order = reader.ReadInt();
            Assert.That(sent[0], Is.EqualTo(CashPacket.BuyResult(order, product.Id).ToArray()));
            Assert.That(sent[1], Is.EqualTo(CashPacket.Balance(100_000 - product.SalePrice).ToArray()));
            Assert.That(session.Currency.Meret, Is.EqualTo(100_000 - product.SalePrice));
            Assert.That(StoredMeret(), Is.EqualTo(100_000 - product.SalePrice));
            Assert.That(BagCount(product.ItemId), Is.Zero);
            Assert.That(StoredCashInventoryQuantity(product.Id), Is.EqualTo(1));
        });
    }

    // The sale price is charged, not the list price; the quantity multiplies it.
    [Test]
    public void On_Buy_ChargesTheSalePriceTimesTheQuantity() {
        Target.CashTestCatalog = true;
        CashProduct product = CashTestCatalog.Find(90000001)!;
        Assert.That(product.SalePrice, Is.LessThan(product.Price));

        Buy(product.Id, 3);

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.EqualTo(100_000 - 3L * product.SalePrice));
            Assert.That(StoredCashInventoryQuantity(product.Id), Is.EqualTo(3));
        });
    }

    [Test]
    public void On_Buy_LimitedStockRunsOut() {
        Target.CashTestCatalog = true;
        CashProduct product = CashTestCatalog.Find(90000002)!;

        Buy(product.Id, 2);
        Assert.That(Sent(), Has.Count.EqualTo(4), "limited buy sends BuyResult, Balance, Inventory, and 0xCA BuyLimitUpdate");
        Buy(product.Id, 2);
        Assert.That(Sent(), Is.EqualTo(new[] { Hex(CashPacket.BuyError(BuyLimitOver)) }));
        Buy(product.Id, 1);
        Assert.That(Sent(), Has.Count.EqualTo(4));
        Buy(product.Id, 1);

        Assert.Multiple(() => {
            Assert.That(Sent(), Is.EqualTo(new[] { Hex(CashPacket.BuyError(BuyLimitOver)) }));
            Assert.That(session.Currency.Meret, Is.EqualTo(100_000 - 3L * product.SalePrice));
            Assert.That(StoredCashInventoryQuantity(product.Id), Is.EqualTo(3));
        });

        // Another character whose personal count is still 0 hits the global stock limit (code 3, sold out).
        var other = new TestGameSession();
        other.Register(TestGameSession.Metadata(product.ItemId, slotMax: 10));
        other.Start();
        other.Session.Currency.Meret = 100_000;
        other.TakeSent();
        handler.Handle(other.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(2);
            writer.WriteInt(product.Id);
            writer.WriteInt(1);
        }));
        Assert.That(Cash(other.TakeSent()).Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(CashPacket.BuyError(SoldOut)) }));
    }

    // Two sessions buy the last piece of a limited product at the same moment: exactly one gets it and pays, the stock is
    // 0, and the other is refused as sold out and keeps its merets.
    [Test]
    public void On_Buy_ConcurrentLastLimitedItemOnlyOneWins() {
        Target.CashTestCatalog = true;
        CashProduct product = CashTestCatalog.Find(90000002)!;
        Buy(product.Id, 2);
        Assert.That(CashTestCatalog.Remaining(product), Is.EqualTo(1));

        var other = new TestGameSession();
        other.Register(TestGameSession.Metadata(product.ItemId, slotMax: 10));
        other.Start();
        other.Session.Currency.Meret = 100_000;
        test.TakeSent();
        other.TakeSent();

        using var gate = new Barrier(2);
        Task first = Task.Run(() => {
            gate.SignalAndWait();
            Buy(product.Id);
        });
        Task second = Task.Run(() => {
            gate.SignalAndWait();
            handler.Handle(other.Session, TestGameSession.Packet(writer => {
                writer.WriteByte(2);
                writer.WriteInt(product.Id);
                writer.WriteInt(1);
            }));
        });
        Task.WaitAll(first, second);

        int otherStored;
        using (var otherCtx = new Maple2.Database.Context.Ms2Context(other.Options)) {
            otherStored = otherCtx.CashInventory.AsNoTracking().Where(row => row.AccountId == other.AccountId && row.ProductId == product.Id).Sum(row => row.Quantity);
        }
        int bought = StoredCashInventoryQuantity(product.Id) + otherStored;
        long spent = 100_000 - session.Currency.Meret - 2L * product.SalePrice + 100_000 - other.Session.Currency.Meret;
        List<byte[]> answers = Cash(test.TakeSent()).Concat(Cash(other.TakeSent())).ToList();
        Assert.Multiple(() => {
            Assert.That(bought, Is.EqualTo(3));
            Assert.That(spent, Is.EqualTo(product.SalePrice));
            Assert.That(CashTestCatalog.Remaining(product), Is.Zero);
            Assert.That(answers.Select(Convert.ToHexString), Does.Contain(Hex(CashPacket.BuyError(SoldOut))));
            // The loser keeps what it had: the first session its 2 earlier buys, the other all of it.
            Assert.That(session.Currency.Meret, Is.EqualTo(100_000 - 2L * product.SalePrice).Or.EqualTo(100_000 - 3L * product.SalePrice));
            Assert.That(other.Session.Currency.Meret, Is.EqualTo(100_000L).Or.EqualTo(100_000L - product.SalePrice));
        });
    }

    // ---- buy refusals: nothing is taken, given or kept in stock ----

    private void AssertRefusedBuy(ByteWriter expected, long merets = 100_000) {
        Assert.Multiple(() => {
            Assert.That(Sent(), Is.EqualTo(new[] { Hex(expected) }));
            Assert.That(session.Currency.Meret, Is.EqualTo(merets));
            Assert.That(StoredMeret(), Is.EqualTo(storedAtStart));
            Assert.That(StoredItemRows(), Is.Zero);
            Assert.That(StoredCashInventoryRows(), Is.Zero);
            Assert.That(session.Item.Inventory.Filter(_ => true), Is.Empty);
        });
    }

    [Test]
    public void On_Buy_TooLittleMeretsRefused() {
        Target.CashTestCatalog = true;
        session.Currency.Meret = 999;
        // The stock a failed buy reserved is given back.
        Buy(1);
        Buy(90000002);

        Assert.That(Sent(), Is.EqualTo(new[] { Hex(CashPacket.BuyError(LackBalance)), Hex(CashPacket.BuyError(LackBalance)) }));
        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.EqualTo(999));
            Assert.That(StoredCashInventoryRows(), Is.Zero);
            Assert.That(CashTestCatalog.Remaining(CashTestCatalog.Find(90000002)!), Is.EqualTo(3));
        });
    }

    [Test]
    public void On_Buy_TheExactPriceIsEnough() {
        Target.CashTestCatalog = true;
        session.Currency.Meret = 1000;

        Buy(1);

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.Zero);
            Assert.That(StoredCashInventoryQuantity(1), Is.EqualTo(1));
        });
    }

    [Test]
    public void On_Buy_FullBagStillStoresInCashInventory() {
        Target.CashTestCatalog = true;
        FillBag();

        Buy(1);

        Assert.Multiple(() => {
            Assert.That(Sent(), Has.Count.EqualTo(3));
            Assert.That(StoredCashInventoryQuantity(1), Is.EqualTo(1));
            Assert.That(BagCount(CashTestCatalog.Find(1)!.ItemId), Is.Zero);
        });
    }

    [Test]
    public void On_Buy_SoldOutRefused() {
        Target.CashTestCatalog = true;

        Buy(90000003);

        AssertRefusedBuy(CashPacket.BuyError(SoldOut));
    }

    // Not yet on sale and sale over: general error 0x6a (not_purchase_date); a product the shop does not have: 0x6d (null_cash_product_data).
    [TestCase(90000005, NotPurchaseDate)]
    [TestCase(90000006, NotPurchaseDate)]
    [TestCase(777, NullProduct)]
    public void On_Buy_ProductNotOnSaleRefused(int productId, int code) {
        Target.CashTestCatalog = true;

        Buy(productId);

        AssertRefusedBuy(CashPacket.Error(BuyCommand, code));
    }

    [TestCase(0)]
    [TestCase(-1)]
    [TestCase(int.MinValue)]
    [TestCase(100)]
    [TestCase(int.MaxValue)]
    [TestCase(11)] // more than the item stacks to in the test data
    public void On_Buy_BadQuantityRefused(int quantity) {
        Target.CashTestCatalog = true;

        Buy(1, quantity);

        AssertRefusedBuy(CashPacket.BuyError(PurchaseUnknown));
    }

    // A price times a quantity that would overflow an int is worked out as a long; the cap on the quantity keeps it small.
    [Test]
    public void On_Buy_PriceNeverOverflows() {
        Target.CashTestCatalog = true;
        long highest = CashTestCatalog.Products.Max(product => (long) product.SalePrice) * CashTestCatalog.MaxQuantity;
        Assert.That(highest, Is.LessThan(int.MaxValue));
    }

    // The merets and the stock a store that is refused held, as they are the moment the account lock is given back: a session
    // save waiting for the lock writes these.
    private (long Meret, int Remaining) atRelease;

    private void WatchRelease(CashProduct product) =>
        test.World.OnRelease = () => atRelease = (session.Currency.Meret, CashTestCatalog.Remaining(product));

    // The wallet and the cash inventory row are stored together; a store that fails gives nothing and takes nothing,
    // and the stock stays. Both are back before the account lock is given back, and given back once.
    [Test]
    public void On_Buy_StoreFailureGivesNothingAndChargesNothing() {
        Target.CashTestCatalog = true;
        WatchRelease(CashTestCatalog.Find(90000002)!);
        test.FailSave = _ => true;

        Buy(90000002);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(atRelease, Is.EqualTo((100_000L, 3)));
            Assert.That(Sent(), Is.EqualTo(new[] { Hex(CashPacket.BuyError(PurchaseUnknown)) }));
            Assert.That(session.Currency.Meret, Is.EqualTo(100_000));
            Assert.That(StoredMeret(), Is.EqualTo(storedAtStart));
            Assert.That(StoredCashInventoryRows(), Is.Zero);
            Assert.That(CashTestCatalog.Remaining(CashTestCatalog.Find(90000002)!), Is.EqualTo(3));
        });
    }

    // ---- gift ----

    [Test]
    public void On_Gift_TakesTheMeretsAndStoresInReceiverCashInventory() {
        Target.CashTestCatalog = true;
        MakeFriend();
        CashProduct product = CashTestCatalog.Find(3)!;

        Gift(product.Id, 2, "FRIEND");

        Assert.Multiple(() => {
            Assert.That(Sent(), Is.EqualTo(new[] { Hex(CashPacket.GiftResult(1, Friend)), Hex(CashPacket.Balance(100_000 - 2 * product.SalePrice)) }));
            Assert.That(session.Currency.Meret, Is.EqualTo(100_000 - 2L * product.SalePrice));
            Assert.That(StoredMeret(), Is.EqualTo(100_000 - 2L * product.SalePrice));
            Assert.That(StoredCashInventoryQuantity(product.Id, OtherAccount), Is.EqualTo(2));
            Assert.That(BagCount(product.ItemId), Is.Zero);
        });
    }

    private void AssertRefusedGift(ByteWriter expected, long friendId = 0) {
        Assert.Multiple(() => {
            Assert.That(Sent(), Is.EqualTo(new[] { Hex(expected) }));
            Assert.That(session.Currency.Meret, Is.EqualTo(100_000));
            Assert.That(StoredMeret(), Is.EqualTo(storedAtStart));
            Assert.That(friendId == 0 || StoredCashInventoryRows(OtherAccount) == 0);
            Assert.That(StoredCashInventoryRows(), Is.Zero);
        });
    }

    [Test]
    public void On_Gift_MissingCharacterRefused() {
        Target.CashTestCatalog = true;

        Gift(1, 1, "nobody");

        AssertRefusedGift(CashPacket.Error(GiftCommand, InvalidGiftName));
    }

    [TestCase("")]
    [TestCase("   ")]
    public void On_Gift_NoNameRefused(string name) {
        Target.CashTestCatalog = true;

        Gift(1, 1, name);

        AssertRefusedGift(CashPacket.Error(GiftCommand, InvalidGiftName));
    }

    // The buyer's own character, and another character of the buyer's account.
    [Test]
    public void On_Gift_OwnAccountRefused() {
        Target.CashTestCatalog = true;
        long friendId = MakeFriend(test.AccountId);

        Gift(1, 1, Friend);

        AssertRefusedGift(CashPacket.Error(GiftCommand, SameAccount), friendId);
    }

    [Test]
    public void On_Gift_RefusedProductRefused() {
        Target.CashTestCatalog = true;
        long friendId = MakeFriend();

        Gift(90000004, 1, Friend);

        AssertRefusedGift(CashPacket.GiftResult(NotGiftable, Friend), friendId);
    }

    [Test]
    public void On_Gift_TooLittleMeretsRefused() {
        Target.CashTestCatalog = true;
        long friendId = MakeFriend();
        session.Currency.Meret = 999;

        Gift(1, 1, Friend);

        Assert.Multiple(() => {
            Assert.That(Sent(), Is.EqualTo(new[] { Hex(CashPacket.GiftResult(LackBalance, Friend)) }));
            Assert.That(session.Currency.Meret, Is.EqualTo(999));
            Assert.That(FriendMail(friendId), Is.Zero);
        });
    }

    [Test]
    public void On_Gift_SoldOutRefused() {
        Target.CashTestCatalog = true;
        long friendId = MakeFriend();

        Gift(90000003, 1, Friend);

        AssertRefusedGift(CashPacket.GiftResult(SoldOut, Friend), friendId);
    }

    [TestCase(0)]
    [TestCase(-5)]
    [TestCase(100)]
    public void On_Gift_BadQuantityRefused(int quantity) {
        Target.CashTestCatalog = true;
        long friendId = MakeFriend();

        Gift(1, quantity, Friend);

        AssertRefusedGift(CashPacket.GiftResult(PurchaseUnknown, Friend), friendId);
    }

    [Test]
    public void On_Gift_ProductNotOnSaleRefused() {
        Target.CashTestCatalog = true;
        long friendId = MakeFriend();

        Gift(90000006, 1, Friend);

        AssertRefusedGift(CashPacket.Error(GiftCommand, NotPurchaseDate), friendId);
    }

    [Test]
    public void On_Gift_StoreFailureGivesNothingAndChargesNothing() {
        Target.CashTestCatalog = true;
        long friendId = MakeFriend();
        WatchRelease(CashTestCatalog.Find(90000002)!);
        test.FailSave = _ => true;

        Gift(90000002, 1, Friend);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(atRelease, Is.EqualTo((100_000L, 3)));
            Assert.That(Sent(), Is.EqualTo(new[] { Hex(CashPacket.GiftResult(PurchaseUnknown, Friend)) }));
            Assert.That(session.Currency.Meret, Is.EqualTo(100_000));
            Assert.That(StoredMeret(), Is.EqualTo(storedAtStart));
            Assert.That(StoredCashInventoryRows(OtherAccount), Is.Zero);
            Assert.That(CashTestCatalog.Remaining(CashTestCatalog.Find(90000002)!), Is.EqualTo(3));
        });
    }

    // The receiver lookup gives its database connection back before the store: no request is open when the account lock is
    // taken, so the store's own never waits behind one held by the same call.
    [Test]
    public void On_Gift_NoRequestIsOpenWhileTheStoreRuns() {
        Target.CashTestCatalog = true;
        MakeFriend();
        int open = 0;
        int openAtLock = -1;
        var options = new DbContextOptionsBuilder(test.Options).LogTo(
            message => open += message.Contains("initialized") ? 1 : -1,
            [CoreEventId.ContextInitialized, CoreEventId.ContextDisposed]).Options;
        typeof(GameStorage).GetField("options", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(test.Storage, options);
        test.World.OnAcquire = () => openAtLock = open;

        Gift(1, 1, Friend);

        Assert.Multiple(() => {
            Assert.That(openAtLock, Is.Zero);
            Assert.That(Sent(), Has.Count.EqualTo(2));
        });
    }

    // ---- the other modes ----

    [Test]
    public void On_RefundAndPickup_AnswerNoSuchProduct_AcceptGiftIsSilent() {
        Target.CashTestCatalog = true;
        Send(4, writer => { writer.WriteInt(1); writer.WriteInt(1); writer.WriteInt(1); });
        Send(7, writer => { writer.WriteInt(1); writer.WriteInt(1); writer.WriteInt(1); writer.WriteBool(false); });
        Send(6, writer => { writer.WriteInt(1); writer.WriteInt(1); });

        Assert.That(Sent(), Is.EqualTo(new[] { Hex(CashPacket.RefundError(7)), Hex(CashPacket.PickupError(2)) }));
    }
}
