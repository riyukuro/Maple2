using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Database.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// MeretMarket 30 for a premium (custom shop) product: what is paid, from which wallet, what is given, and the
// trophies it counts. The product ids are the KR package trophies' (limited_bundle_buy), the rest made up.
public class MeretMarketPremiumTests {
    private const int ItemId = 20000001;
    private const int Design = 11300001;
    private const int Town = 90000100;
    private const int Package = 3000147; // trophy 92000104's code
    private const int OtherPackage = 3000148; // trophy 92000105's code
    private const int BigPack = 3000900; // Package's additionalQuantity child
    private const int Trophy = 92000104;
    private const int OtherTrophy = 92000105;

    private TestGameSession test = null!;
    private GameSession session => test.Session;

    [SetUp]
    public void SetUp() {
        // Its own in-memory store, with the save fault hook (FailSave).
        test = new TestGameSession();
        // The KR rows: one grade, the condition limited_bundle_buy (110) with the product as its code and goal 1.
        test.AddAchievement(TestGameSession.Trophy(Trophy, ConditionType.limited_bundle_buy, [1], codes: [Package]),
            TestGameSession.Trophy(OtherTrophy, ConditionType.limited_bundle_buy, [1], codes: [OtherPackage]));
        test.SetTable(new UgcDesignTable(new Dictionary<int, UgcDesignTable.Entry> {
            [Design] = new(1, MeretMarketCurrencyType.Meret, 390, 0, 0, true),
        }));
        test.Register(TestGameSession.Metadata(ItemId, slotMax: 1000), TestGameSession.Metadata(Design, EquipSlot.CP, slotMax: 1));
        test.Start();
        test.EnterMap(TestGameSession.Map(Town));
        session.Currency.Meret = 5000;
        session.Currency.GameMeret = 5000;
        session.Currency.Meso = 5000;
        test.TakeSent();
    }

    private static MeretMarketItemMetadata Row(int id, int parentId = 0, int quantity = 1, int bonus = 0, long price = 100, long salePrice = 0,
                                               MeretMarketCurrencyType currency = MeretMarketCurrencyType.Meret, long saleStart = 0, long saleEnd = 0,
                                               JobFilterFlag job = (JobFilterFlag) ~0, short minLevel = 0, short maxLevel = 0, int achievement = 0,
                                               int days = 0) {
        return new MeretMarketItemMetadata(id, parentId, 1, string.Empty, MeretMarketBannerTag.None, ItemId, 1, quantity, bonus, days,
            MeretMarketItemSaleTag.None, currency, price, salePrice, saleStart, saleEnd, job, false, minLevel, maxLevel, achievement, 0, false, false,
            false, string.Empty, 0, 0);
    }

    private void SetMarket(params MeretMarketItemMetadata[] rows) {
        object server = typeof(GameSession).GetField("server", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        var table = new MeretMarketTable(rows.ToDictionary(row => row.Id));
        typeof(Maple2.Server.Game.GameServer).GetField("premiumMarketCache", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(server, Maple2.Server.Game.GameServer.PremiumMarket(table, id => session.ItemMetadata.TryGet(id, out ItemMetadata? item) ? item : null));
    }

    // BuyPacket::Write: kind, the product, the design, flag, the child product, a long, index, count, shop id, the gift
    // fields, the price the client shows, a flag and the pay type (3, merets), then four ints.
    private void Buy(int premiumId, int childId = 0, long ugcId = 0, bool gift = false, string receiver = "", long shownPrice = 1) {
        new MeretMarketHandler { TableMetadata = test.TableMetadata, ServerTableMetadata = test.ServerTableMetadata, BanWordStorage = null! }
            .Handle(session, TestGameSession.Packet(writer => {
                writer.WriteByte(30);
                writer.WriteByte(ugcId > 0 ? (byte) 1 : (byte) 0);
                writer.WriteInt(premiumId);
                writer.WriteLong(ugcId);
                writer.WriteInt(0);
                writer.WriteInt(childId);
                writer.WriteLong(0);
                writer.WriteInt(0);
                writer.WriteInt(1);
                writer.WriteInt(0);
                writer.WriteBool(gift);
                writer.WriteUnicodeString(receiver);
                writer.WriteUnicodeString(string.Empty);
                writer.WriteLong(shownPrice);
                writer.WriteBool(false);
                writer.WriteByte(3);
                writer.WriteInt(0);
                writer.WriteInt(0);
                writer.WriteInt(0);
                writer.WriteInt(0);
            }));
    }

    // The 0x1E (bought) or 0x1F (refused, with its code last) answer.
    private (byte Sub, int Code) Answer() {
        byte[] answer = test.TakeSent().Single(p => TestGameSession.Op(p) == SendOp.MeretMarket);
        return (answer[2], answer[2] == 0x1F ? BitConverter.ToInt32(answer, answer.Length - 4) : 0);
    }

    private long Owned() => session.Item.Inventory.Find(ItemId).Sum(item => item.Amount);

    private void AssertNothingPaid() {
        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.EqualTo(5000));
            Assert.That(session.Currency.GameMeret, Is.EqualTo(5000));
            Assert.That(session.Currency.Meso, Is.EqualTo(5000));
            Assert.That(Owned(), Is.Zero);
        });
    }

    // limited_bundle_buy counts the product bought: the package's trophy completes, the other package's does not move.
    // Before, nothing raised it and the nine KR package trophies could not be had.
    [Test]
    public void BuyingAPackage_CompletesItsTrophy() {
        SetMarket(Row(Package), Row(OtherPackage));

        Buy(Package);

        Assert.Multiple(() => {
            Assert.That(Answer().Sub, Is.EqualTo(0x1E));
            Assert.That(session.Achievement.HasAchievement(Trophy), Is.True);
            Assert.That(test.TrophyCounter(OtherTrophy) ?? 0, Is.Zero);
        });
    }

    // The same buy packet twice, for a package that may be bought once: its row asks for its own trophy not had
    // (the trophy is the KR one that counts the product; the requirement is made up here). The first buy completes
    // the trophy, so the repeat is refused (0xB1) before paying: the price is taken once and one item given.
    [Test]
    public void ARepeatedBuyOfAOnceOnlyPackage_IsRefusedAndPaysOnce() {
        SetMarket(Row(Package, achievement: Trophy));

        Buy(Package);
        (byte Sub, int Code) first = Answer();
        Buy(Package);
        (byte Sub, int Code) second = Answer();

        Assert.Multiple(() => {
            Assert.That(first.Sub, Is.EqualTo(0x1E));
            Assert.That(second, Is.EqualTo(((byte) 0x1F, ClientCodes.OfMeretMarket(0xB1))));
            Assert.That(session.Currency.Meret, Is.EqualTo(4900));
            Assert.That(Owned(), Is.EqualTo(1));
        });
    }

    // A furnishing bought into a stored stack: the bought row (the character's from the purchase save) goes to owner
    // 0 in the save that raises the stack, so a crash before the next bag save holds the cube once. Before, the stack
    // was written while the bought row waited for the bag save, and a reload had the cube in both.
    [Test]
    public void AFurnishingJoiningAStoredStack_IsHeldOnceWithNoBagSave() {
        const int cube = 50400001;
        test.Register(TestGameSession.Metadata(cube, slotMax: 5));
        Assert.That(session.Item.Furnishing.AddCube(cube), Is.Not.Zero);
        SetMarket(Row(Package) with { ItemId = cube });

        Buy(Package);

        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        List<(long OwnerId, int Amount)> rows = context.Item.AsNoTracking().Where(row => row.ItemId == cube).AsEnumerable()
            .Select(row => (row.OwnerId, row.Amount)).ToList();
        Assert.Multiple(() => {
            Assert.That(Answer().Sub, Is.EqualTo(0x1E));
            Assert.That(session.Item.Furnishing.GetItem(cube)?.Amount, Is.EqualTo(2));
            Assert.That(rows.Where(row => row.OwnerId == test.AccountId).Sum(row => row.Amount), Is.EqualTo(2));
            Assert.That(rows.Where(row => row.OwnerId != test.AccountId && row.OwnerId != 0), Is.Empty, "no row is left with the character");
        });
    }

    // A refused buy counts nothing, and neither does a design.
    [Test]
    public void ARefusedBuy_OrADesign_CountsNothing() {
        SetMarket(Row(Package, price: 6000));
        Buy(Package);
        Assert.That(Answer().Code, Is.EqualTo(0x88));

        Buy(0, ugcId: 999999);
        Assert.That(Answer().Code, Is.EqualTo(0x6A));

        Assert.That(test.TrophyCounter(Trophy) ?? 0, Is.Zero);
    }

    // The price is the server's: the sale price when the row has one, else the price (the client shows 0 for such a
    // row, so its shown price is not compared).
    [TestCase(100L, 0L, 0L, 4900L)]
    [TestCase(100L, 70L, 70L, 4930L)]
    public void TheRowsPriceIsPaid(long price, long salePrice, long shown, long left) {
        SetMarket(Row(Package, price: price, salePrice: salePrice));

        Buy(Package, shownPrice: shown);

        Assert.Multiple(() => {
            Assert.That(Answer().Sub, Is.EqualTo(0x1E));
            Assert.That(session.Currency.Meret, Is.EqualTo(left));
            Assert.That(Owned(), Is.EqualTo(1));
        });
    }

    // A page with another price, dearer or cheaper, is an old page: 0x95, nothing paid or given. Before, the server took
    // its own price without a word. A bigger pack is compared with its own price, not its parent's.
    [TestCase(0, 69L)]
    [TestCase(0, 100L)]
    [TestCase(0, -70L)]
    [TestCase(BigPack, 70L)]
    public void AnotherPriceThanTheRows_IsRefused(int childId, long shown) {
        SetMarket(Row(Package, price: 100, salePrice: 70), Row(BigPack, parentId: Package, quantity: 10, price: 800, salePrice: 600));

        Buy(Package, childId: childId, shownPrice: shown);

        Assert.That(Answer(), Is.EqualTo(((byte) 0x1F, ClientCodes.OfMeretMarket(0x95))));
        AssertNothingPaid();
        Assert.That(test.TrophyCounter(Trophy) ?? 0, Is.Zero);

        Buy(Package, childId: childId, shownPrice: childId == 0 ? 70 : 600);
        Assert.That(Answer().Sub, Is.EqualTo(0x1E));
    }

    // The quantity and the bonus quantity are given; a bigger pack (a child row) is the parent's item in its own quantity
    // at its own price, and its own id counts for the trophies.
    [Test]
    public void ABiggerPack_GivesItsQuantityAtItsPrice() {
        SetMarket(Row(Package, quantity: 1, bonus: 1), Row(BigPack, parentId: Package, quantity: 10, bonus: 2, price: 800));

        Buy(Package);
        Assert.That(Answer().Sub, Is.EqualTo(0x1E));
        Assert.That(Owned(), Is.EqualTo(2));

        Buy(Package, childId: BigPack);
        Assert.Multiple(() => {
            Assert.That(Answer().Sub, Is.EqualTo(0x1E));
            Assert.That(Owned(), Is.EqualTo(14));
            Assert.That(session.Currency.Meret, Is.EqualTo(5000 - 100 - 800));
        });
    }

    // An unknown bigger pack is not on sale and costs nothing.
    [Test]
    public void AnUnknownPack_IsNotOnSale() {
        SetMarket(Row(Package), Row(BigPack, parentId: Package));
        Buy(Package, childId: BigPack + 1);
        Assert.That(Answer().Code, Is.EqualTo(0x6A));
        AssertNothingPaid();
    }

    // The row's currency is the wallet: merets, red merets only, or mesos, whatever pay type the client sends.
    [TestCase(MeretMarketCurrencyType.Meret, 4900L, 5000L, 5000L)]
    [TestCase(MeretMarketCurrencyType.RedMeret, 5000L, 4900L, 5000L)]
    [TestCase(MeretMarketCurrencyType.Meso, 5000L, 5000L, 4900L)]
    public void TheRowsCurrency_IsTheWallet(MeretMarketCurrencyType currency, long meret, long red, long meso) {
        SetMarket(Row(Package, currency: currency));

        Buy(Package);

        Assert.Multiple(() => {
            Assert.That(Answer().Sub, Is.EqualTo(0x1E));
            Assert.That(session.Currency.Meret, Is.EqualTo(meret));
            Assert.That(session.Currency.GameMeret, Is.EqualTo(red));
            Assert.That(session.Currency.Meso, Is.EqualTo(meso));
        });
    }

    // Too few red merets or mesos: the generic error with the wallet's notice, nothing taken.
    [TestCase(MeretMarketCurrencyType.RedMeret)]
    [TestCase(MeretMarketCurrencyType.Meso)]
    public void TooLittleInTheWallet_PaysNothing(MeretMarketCurrencyType currency) {
        SetMarket(Row(Package, currency: currency, price: 6000));
        Buy(Package);
        List<byte[]> sent = test.TakeSent();
        byte[] market = sent.Single(p => TestGameSession.Op(p) == SendOp.MeretMarket);
        Assert.Multiple(() => {
            Assert.That(market[2], Is.EqualTo(0x1F));
            Assert.That(sent.Count(p => TestGameSession.Op(p) == SendOp.Notice), Is.EqualTo(1));
        });
        AssertNothingPaid();
    }

    // The sale window: before its start not on sale, after its end expired; inside it bought.
    [Test]
    public void TheSaleWindow_IsChecked() {
        long now = DateTime.Now.ToEpochSeconds();
        SetMarket(Row(Package, saleStart: now + 3600), Row(OtherPackage, saleEnd: now - 3600), Row(BigPack, saleStart: now - 3600, saleEnd: now + 3600));

        Buy(Package);
        Assert.That(Answer().Code, Is.EqualTo(0x6A));
        Buy(OtherPackage);
        Assert.That(Answer().Code, Is.EqualTo(ClientCodes.OfMeretMarket(0xAC)));
        AssertNothingPaid();

        Buy(BigPack);
        Assert.That(Answer().Sub, Is.EqualTo(0x1E));
    }

    // A bigger pack keeps its own sale window: its parent on sale does not put an ended pack on sale.
    [Test]
    public void ABiggerPacksOwnSaleWindow_IsChecked() {
        long now = DateTime.Now.ToEpochSeconds();
        SetMarket(Row(Package), Row(BigPack, parentId: Package, saleEnd: now - 3600));
        Buy(Package, childId: BigPack);
        Assert.That(Answer().Code, Is.EqualTo(ClientCodes.OfMeretMarket(0xAC)));
        AssertNothingPaid();
    }

    // The level range, the jobs and the trophy already had refuse the buy before anything is paid.
    [Test]
    public void TheRowsLimits_RefuseBeforePaying() {
        short level = session.Player.Value.Character.Level;
        test.AddAchievement(TestGameSession.Trophy(Trophy + 1000, ConditionType.limited_bundle_buy, [1], codes: [1]));
        session.ConditionUpdate(ConditionType.limited_bundle_buy, codeLong: 1);
        SetMarket(Row(Package, minLevel: (short) (level + 1)), Row(OtherPackage, maxLevel: (short) Math.Max(1, level - 1)),
            Row(BigPack, job: JobFilterFlag.None), Row(BigPack + 1, achievement: Trophy + 1000));

        Buy(Package);
        Assert.That(Answer().Code, Is.EqualTo(ClientCodes.OfMeretMarket(0xB4)));
        if (level > 1) {
            Buy(OtherPackage);
            Assert.That(Answer().Code, Is.EqualTo(ClientCodes.OfMeretMarket(0xB4)));
        }
        Buy(BigPack);
        Assert.That(Answer().Code, Is.EqualTo(ClientCodes.OfMeretMarket(0xB5)));
        Buy(BigPack + 1);
        Assert.That(Answer().Code, Is.EqualTo(ClientCodes.OfMeretMarket(0xB1)));
        AssertNothingPaid();
    }

    // A product with days lasts that long from the buy.
    [Test]
    public void AProductWithDays_Expires() {
        SetMarket(Row(Package, days: 7));
        Buy(Package);
        Assert.That(Answer().Sub, Is.EqualTo(0x1E));
        Item item = session.Item.Inventory.Find(ItemId).Single();
        Assert.That(item.ExpiryTime, Is.EqualTo(DateTime.Now.AddDays(7).ToEpochSeconds()).Within(5));
    }

    // A product without the gift flag sent as a gift is refused and costs nothing (gifts: MeretMarketGiftTests).
    [Test]
    public void AGiftOfAProductWithoutTheGiftFlag_IsRefused() {
        SetMarket(Row(Package));
        Buy(Package, gift: true, receiver: "Someone");
        Assert.That(Answer().Code, Is.EqualTo(ClientCodes.OfMeretMarket(0xA4)));
        AssertNothingPaid();
        Assert.That(test.TrophyCounter(Trophy) ?? 0, Is.Zero);
    }
    // The save of the wallet: SaveCurrency writes the account's and the character's currency columns.
    private static bool WalletSave(DbContext context) =>
        context.ChangeTracker.Entries().Any(entry => entry.State == EntityState.Modified && entry.Entity is Maple2.Database.Model.Account or Maple2.Database.Model.Character);

    private long StoredMeret() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.Account.AsNoTracking().Single(row => row.Id == test.AccountId).Currency.Meret;
    }

    // Item rows of the product: (owner, amount).
    private List<(long Owner, int Amount)> ItemRows() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.Item.AsNoTracking().Where(row => row.ItemId == ItemId).AsEnumerable().Select(row => (row.OwnerId, row.Amount)).ToList();
    }

    // The buyer's wallet, the sale and the item's bag row are stored in one transaction: the stored wallet holds the
    // take at once. Before, the item row and the sale were stored and the wallet only after them, so a crash in
    // between kept the item and gave the merets back.
    [Test]
    public void APremiumBuy_StoresTheWalletWithTheItem() {
        SetMarket(Row(Package));

        Buy(Package);

        Assert.Multiple(() => {
            Assert.That(Answer().Sub, Is.EqualTo(0x1E));
            Assert.That(session.Currency.Meret, Is.EqualTo(4900));
            Assert.That(StoredMeret(), Is.EqualTo(4900));
            Assert.That(Owned(), Is.EqualTo(1));
            Assert.That(ItemRows(), Is.EqualTo(new[] { (test.CharacterId, 1) }));
        });
    }

    // The wallet cannot be stored: nothing is given or charged, and the answer is the generic error.
    [TestCase(MeretMarketCurrencyType.Meret)]
    [TestCase(MeretMarketCurrencyType.RedMeret)]
    [TestCase(MeretMarketCurrencyType.Meso)]
    public void APremiumBuyWhoseWalletIsNotStored_GivesNothing(MeretMarketCurrencyType currency) {
        SetMarket(Row(Package, currency: currency));
        test.FailSave = WalletSave;

        Buy(Package);
        test.FailSave = null;

        Assert.That(Answer().Code, Is.EqualTo(1));
        AssertNothingPaid();
        Assert.That(ItemRows(), Is.Empty);
        Assert.That(test.TrophyCounter(Trophy) ?? 0, Is.Zero);
    }

    // A bag that does not take the item: it goes by mail, stored with the wallet. Also a pack above SlotMax with one
    // slot open: the bag takes it only whole (pieces of SlotMax), so it is mailed; before, the bag row was stored, the
    // add refused it, and the buyer saw nothing until a relog.
    [TestCase(1, 0)]
    [TestCase(1500, 1)]
    public void APremiumBuyIntoAFullBag_MailsTheItem(int quantity, int slots) {
        SetMarket(Row(Package, quantity: quantity));
        var tabs = (Dictionary<InventoryType, Maple2.Server.Game.Manager.Items.ItemCollection>) typeof(Maple2.Server.Game.Manager.Items.InventoryManager)
            .GetField("tabs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session.Item.Inventory)!;
        InventoryType type = session.Field!.ItemDrop.CreateItem(ItemId)!.Inventory;
        tabs[type] = new Maple2.Server.Game.Manager.Items.ItemCollection((short) slots);

        Buy(Package);

        using GameStorage.Request db = test.Storage.Context();
        Mail mail = db.GetAllMail(test.CharacterId).Single();
        Assert.Multiple(() => {
            Assert.That(Answer().Sub, Is.EqualTo(0x1E));
            Assert.That(StoredMeret(), Is.EqualTo(4900));
            Assert.That(mail.Items.Select(item => (item.Id, item.Amount)), Is.EqualTo(new[] { (ItemId, quantity) }));
            Assert.That(ItemRows(), Is.EqualTo(new[] { (mail.Id, quantity) }));
            Assert.That(test.World.MailNotifications.Select(notice => notice.MailId), Is.EqualTo(new[] { mail.Id }));
        });
    }

    // The buyer's own mail: the World is told of it and not waited for.
    [Test]
    public void APremiumBuyIntoAFullBag_DoesNotWaitForAHungWorld() {
        SetMarket(Row(Package));
        var tabs = (Dictionary<InventoryType, Maple2.Server.Game.Manager.Items.ItemCollection>) typeof(Maple2.Server.Game.Manager.Items.InventoryManager)
            .GetField("tabs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session.Item.Inventory)!;
        tabs[session.Field!.ItemDrop.CreateItem(ItemId)!.Inventory] = new Maple2.Server.Game.Manager.Items.ItemCollection(0);

        bool ended = test.World.EndsWhileMailNoticesHang(() => Buy(Package));

        using GameStorage.Request db = test.Storage.Context();
        Mail mail = db.GetAllMail(test.CharacterId).Single();
        Assert.Multiple(() => {
            Assert.That(ended, Is.True, "the purchase waited for the World's answer to the notice");
            Assert.That(Answer().Sub, Is.EqualTo(0x1E));
            Assert.That(test.World.MailNotifications.Select(notice => (notice.CharacterId, notice.MailId)), Is.EqualTo(new[] { (test.CharacterId, mail.Id) }));
        });
    }

    // The bag fills between the room check and the add (here while the purchase is stored): the stored item is mailed
    // (the handler logs an error naming the character, the item and the price). Before, the row stayed unshown.
    [Test]
    public void APremiumBuyWhoseBagFillsMeanwhile_MailsTheItem() {
        SetMarket(Row(Package));
        var tabs = (Dictionary<InventoryType, Maple2.Server.Game.Manager.Items.ItemCollection>) typeof(Maple2.Server.Game.Manager.Items.InventoryManager)
            .GetField("tabs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session.Item.Inventory)!;
        InventoryType type = session.Field!.ItemDrop.CreateItem(ItemId)!.Inventory;
        test.FailSave = context => {
            if (context.ChangeTracker.Entries<Maple2.Database.Model.Item>().Any(entry => entry.State == EntityState.Added)) {
                tabs[type] = new Maple2.Server.Game.Manager.Items.ItemCollection(0);
            }
            return false;
        };

        Buy(Package);
        test.FailSave = null;

        using GameStorage.Request db = test.Storage.Context();
        Mail mail = db.GetAllMail(test.CharacterId).Single();
        Assert.Multiple(() => {
            Assert.That(Answer().Sub, Is.EqualTo(0x1E));
            Assert.That(StoredMeret(), Is.EqualTo(4900));
            Assert.That(ItemRows(), Is.EqualTo(new[] { (mail.Id, 1) }));
            Assert.That(Owned(), Is.Zero);
            Assert.That(test.World.MailNotifications.Select(notice => notice.MailId), Is.EqualTo(new[] { mail.Id }));
        });
    }
}
