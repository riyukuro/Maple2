using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Session;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// A design sold while its seller is online: the sale is stored by the buyer's session, the seller's session holds
// the listings as they were at its login and saves them at logout and when the sales tab opens.
public class UgcMarketSaleTests {
    private static UgcMarketItem List(TestGameSession test, long price) {
        ItemMetadata metadata = TestGameSession.Metadata(11300001, EquipSlot.CP, slotMax: 1);
        test.Register(metadata);
        using GameStorage.Request db = test.Storage.Context();
        return db.CreateUgcMarketItem(new UgcMarketItem(metadata) {
            Price = price,
            TabId = 1,
            Status = UgcMarketListingStatus.Active,
            ListingEndTime = DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds(),
            PromotionEndTime = 0,
            SellerAccountId = test.AccountId,
            SellerCharacterId = test.CharacterId,
            SellerCharacterName = "Seller",
            Description = string.Empty,
            Tags = [],
            Look = new UgcItemLook { Name = "Design" },
            Blueprint = new ItemBlueprint(),
        }) ?? throw new InvalidOperationException("listing not created");
    }

    // The seller's login: the market manager reads the account's listings (and the favourite designers, none).
    private static GameSession Login(TestGameSession test) {
        GameSession session = test.Start();
        typeof(ConfigManager).GetField("favoriteDesigners", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session.Config, new List<long>());
        session.UgcMarket = new UgcMarketManager(session);
        return session;
    }

    private static SoldUgcMarketItem Sell(TestGameSession test, long id) {
        using GameStorage.Request db = test.Storage.Context();
        UgcMarketItem listing = db.GetUgcMarketItem(id) ?? throw new InvalidOperationException("listing not found");
        return UgcMarketManager.RecordSale(db, listing) ?? throw new InvalidOperationException("sale not stored");
    }

    private static long StoredTotal(TestGameSession test) {
        using GameStorage.Request db = test.Storage.Context();
        return UgcMarketManager.SalesTotal(db.GetUgcListingsByAccountId(test.AccountId).Values);
    }

    // Two sales at 3,000 while the seller is online, then the seller's save: the total stays 6,000, so the third
    // sale is on the second step (60%). The global table has one step (75%) for every seller; the total counts the same.
    [Test]
    public void SellerSave_KeepsTheSalesOfTheBuyers() {
        long firstStep = ClientVersion.IsGms2 ? 2250 : 2100;
        long secondStep = ClientVersion.IsGms2 ? 2250 : 1800;
        var test = new TestGameSession();
        long id = List(test, 3000).Id;
        GameSession seller = Login(test);

        Assert.That(Sell(test, id).Profit, Is.EqualTo(firstStep));
        Assert.That(Sell(test, id).Profit, Is.EqualTo(firstStep));
        using (GameStorage.Request db = test.Storage.Context()) {
            seller.UgcMarket.Save(db);
        }

        Assert.Multiple(() => {
            Assert.That(StoredTotal(test), Is.EqualTo(6000));
            Assert.That(Sell(test, id).Profit, Is.EqualTo(secondStep));
            Assert.That(StoredTotal(test), Is.EqualTo(9000));
        });
    }

    // A sale carries its time: the client shows it as the sale's date and counts the payment's wait from it,
    // and the profit cannot be collected before that wait is over.
    [Test]
    public void Sale_IsStoredWithItsTime() {
        var test = new TestGameSession();
        long id = List(test, 3000).Id;
        GameSession seller = Login(test);
        long before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        SoldUgcMarketItem sold = Sell(test, id);
        seller.UgcMarket.RefreshSales();
        seller.UgcMarket.CollectProfit(sold.Id);

        using GameStorage.Request db = test.Storage.Context();
        SoldUgcMarketItem stored = db.GetMySoldUgcListings(test.AccountId)[sold.Id];
        Assert.Multiple(() => {
            Assert.That(sold.SoldTime, Is.InRange(before - 1, before + 60));
            Assert.That(stored.SoldTime, Is.InRange(before - 1, before + 60));
        });
    }

    // A sale whose payment wait is over: its stored time moved back past the wait.
    private static SoldUgcMarketItem Due(TestGameSession test, long id) {
        SoldUgcMarketItem sold = Sell(test, id);
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        context.SoldUgcMarketItem.Find(sold.Id)!.SoldTime = DateTime.Now.AddDays(-(Constant.UGCShopProfitDelayDays + 1));
        context.SaveChanges();
        return sold;
    }

    // A collect pays the profit and takes the sale's row in one store, the profit added under its account lock.
    // Another save of the wallet before that store cannot store the profit before the row goes: with the row's delete
    // then refused (as a crash before it), the stored wallet holds no profit and the row stays, so the next collect
    // pays it once. Before, the profit was added before the store: that save stored it, and the row stayed too,
    // which paid it twice.
    [TestCase(false)]
    [TestCase(true)]
    public void CollectProfit_NoOtherSaveStoresTheProfitBeforeTheRowGoes(bool refused) {
        var test = new TestGameSession();
        long id = List(test, 3000).Id;
        GameSession seller = Login(test);
        SoldUgcMarketItem sold = Due(test, id);
        seller.UgcMarket.RefreshSales();

        // The other save (a timed save, another purchase) runs on another thread as the collect asks for the account
        // lock, so it is stored first. Before, the profit was in the wallet by then.
        bool other = false;
        test.World.OnAcquire = () => {
            if (other) {
                return;
            }
            other = true;
            System.Threading.Tasks.Task.Run(() => seller.SavePurchase()).Wait();
        };
        if (refused) {
            test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.SoldUgcMarketItem>()
                .Any(entry => entry.State == EntityState.Deleted);
        }
        seller.UgcMarket.CollectProfit(sold.Id);
        Assert.That(other, Is.True);
        test.World.OnAcquire = null;
        test.FailSave = null;

        using var read = new Maple2.Database.Context.Ms2Context(test.Options);
        long storedMeret = read.Account.Find(test.AccountId)!.Currency.Meret;
        bool rowKept = read.SoldUgcMarketItem.Find(sold.Id) != null;
        Assert.Multiple(() => {
            Assert.That(storedMeret, Is.EqualTo(refused ? 0 : sold.Profit));
            Assert.That(rowKept, Is.EqualTo(refused));
            Assert.That(seller.Currency.Meret, Is.EqualTo(refused ? 0 : sold.Profit));
        });
    }

    // A listing row whose blueprint column holds the column default `{}` is written to the client with an
    // empty builder name.
    [Test]
    public void Blueprint_OfTheColumnDefaultIsWritten() {
        Maple2.Database.Model.ItemBlueprint stored =
            System.Text.Json.JsonSerializer.Deserialize<Maple2.Database.Model.ItemBlueprint>("{}")!;
        ItemBlueprint blueprint = stored;

        var writer = new Maple2.PacketLib.Tools.ByteWriter();
        Assert.DoesNotThrow(() => blueprint.WriteTo(writer));
        Assert.That(writer.Length, Is.EqualTo(8 + 12 + 8 + 4 + 16 + 2));
    }

    // The seller's save writes the listing from the game's copy: a row loaded with the column default is stored
    // with the empty name after it, not as `{}` again.
    [Test]
    public void Blueprint_OfTheColumnDefaultIsNotStoredBackAsIs() {
        Maple2.Database.Model.ItemBlueprint stored =
            System.Text.Json.JsonSerializer.Deserialize<Maple2.Database.Model.ItemBlueprint>("{}")!;
        ItemBlueprint game = stored;
        Maple2.Database.Model.ItemBlueprint saved = game;

        Assert.That(saved.CharacterName, Is.EqualTo(string.Empty));
    }

    // A sale that cannot be stored (here: an entry without a name) leaves the listing's count, in the store and in
    // the context that tried it: a later sale through the same context counts one.
    [Test]
    public void FailingSale_LeavesTheCount() {
        var test = new TestGameSession();
        long id = List(test, 3000).Id;

        using (GameStorage.Request db = test.Storage.Context()) {
            SoldUgcMarketItem? failed = db.AddUgcMarketSale(id, new SoldUgcMarketItem {
                AccountId = test.AccountId,
                Price = 3000,
                Name = null!,
                Profit = 2100,
            });
            Assert.That(failed, Is.Null);
            Assert.That(StoredTotal(test), Is.EqualTo(0));

            SoldUgcMarketItem? stored = db.AddUgcMarketSale(id, new SoldUgcMarketItem {
                AccountId = test.AccountId,
                Price = 3000,
                Name = "Design",
                Profit = 2100,
            });
            Assert.That(stored, Is.Not.Null);
        }

        using GameStorage.Request check = test.Storage.Context();
        Assert.Multiple(() => {
            Assert.That(StoredTotal(test), Is.EqualTo(3000));
            Assert.That(check.GetMySoldUgcListings(test.AccountId), Has.Count.EqualTo(1));
        });
    }

    // The sales tab (which saves) and taking the listing off the market leave the count, and the seller's own copy
    // follows the stored count.
    [Test]
    public void SellerRefreshAndUnlist_KeepTheSalesOfTheBuyers() {
        var test = new TestGameSession();
        long id = List(test, 3000).Id;
        GameSession seller = Login(test);
        Sell(test, id);
        Sell(test, id);

        seller.UgcMarket.RefreshSales();
        Assert.That(seller.UgcMarket.TryGetItem(id, out UgcMarketItem? held), Is.True);
        int heldCount = held!.SalesCount;
        Sell(test, id);
        seller.UgcMarket.UnlistItem(id);

        Assert.Multiple(() => {
            Assert.That(heldCount, Is.EqualTo(2));
            Assert.That(StoredTotal(test), Is.EqualTo(9000));
            Assert.That(test.Errors, Is.Empty);
        });
    }
}
