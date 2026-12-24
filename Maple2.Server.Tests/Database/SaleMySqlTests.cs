using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Shop;
using Maple2.Model.Metadata;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Database;

// An item sold to a shop and one listed on the black market: the item's row and the mesos are one store. Refused, the
// item is back in the bag and the wallet as it was, in memory and in the database, and the player is told.
public class SaleMySqlTests : MySqlSessionTests {
    private const int ShopId = 109, SoldId = 20000003;
    private const long Mesos = 100000;

    private Item stack = null!;

    [SetUp]
    public void SetUp() {
        Login();
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with {
            BlackMarketSellMinPrice = 1,
            BlackMarketSellMaxPrice = 1000000,
            BlackMarketSellEndDay = 2,
        });
        test.SetServerTable(new ShopTable(new Dictionary<int, ShopMetadata> {
            [ShopId] = new(ShopId, 0, "shop", default, false, false, false, false, false, false, false, 0, false,
                new ShopRestockData(ResetType.Default, ShopCurrencyType.Meso, ShopCurrencyType.Meso, 0, 0, 0, false, true, false)),
        }));
        test.SetServerTable(new ShopItemTable(new Dictionary<int, Dictionary<int, ShopItemMetadata>> { [ShopId] = new() }));
        ItemMetadata sold = Stack(SoldId);
        stack = test.Store(sold with { Property = sold.Property with { SellPrices = [70, 0, 0, 0, 0, 0] } }, 5);
        Start();
        session.Currency.Meso = Mesos;
        session.Shop.Load(ShopId);
        SaveAll();
    }

    // Stops the next store at its item rows or at its commit.
    private void Stop(string at) {
        switch (at) {
            case "rows":
                test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Item>().Any(entry => entry.Property(row => row.OwnerId).IsModified);
                break;
            case "commit":
                FailCommit(stored: false);
                break;
            case "answer":
                FailCommit(stored: true);
                break;
        }
    }

    private void AssertAsBefore(string error) {
        test.FailSave = null;
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Does.Contain(error));
        for (int i = 0; i < 2; i++) {
            Assert.That((BagCount(SoldId), session.Currency.Meso), Is.EqualTo((5, Mesos)), "in memory");
            Assert.That((StoredCount(SoldId), test.StoredMeso()), Is.EqualTo((5, Mesos)), "in the database");
            Assert.That(session.Item.Inventory.Filter(item => item.Id == SoldId), Has.Count.EqualTo(1), "one stack, as before");
            Assert.That(test.Mailed(SoldId), Is.Zero);
            // The next save changes nothing.
            SaveAll();
        }
    }

    [Test]
    public void ARefusedSaleLeavesItemAndWallet([Values(5, 2)] int amount, [Values("rows", "commit")] string at) {
        Stop(at);
        session.Shop.Sell(stack.Uid, amount);
        AssertAsBefore(Convert.ToHexString(ShopPacket.Error(ShopError.s_err_no_notice, 5).ToArray()));
        session.Shop.Sell(session.Item.Inventory.Filter(item => item.Id == SoldId).Single().Uid, amount);
        Assert.That((BagCount(SoldId), StoredCount(SoldId), test.StoredMeso()), Is.EqualTo((5 - amount, 5 - amount, Mesos + 70 * amount)), "and can be made again");
    }

    [Test]
    public void ASaleIsStoredWithItsMesos([Values(5, 2)] int amount, [Values("", "answer")] string at) {
        Stop(at);
        session.Shop.Sell(stack.Uid, amount);
        Assert.That((BagCount(SoldId), session.Currency.Meso), Is.EqualTo((5 - amount, Mesos + 70 * amount)));
        Assert.That((StoredCount(SoldId), test.StoredMeso()), Is.EqualTo((5 - amount, Mesos + 70 * amount)));
    }

    // A full buy-back list lets go of its oldest entry for a sale that is stored, and of none for a refused one.
    [Test]
    public void ARefusedSaleKeepsTheOldestBuyBack() {
        ItemMetadata cheap = Stack(SoldId + 1);
        Item pile = test.Store(cheap with { Property = cheap.Property with { SellPrices = [1, 0, 0, 0, 0, 0] } }, 50);
        Assert.That(session.Item.Inventory.Add(pile, commit: true), Is.True);
        for (int i = 0; i < Maple2.Model.Metadata.Constant.MaxBuyBackItems; i++) {
            session.Shop.Sell(pile.Uid, 1);
        }
        string removed = Convert.ToHexString(ShopPacket.RemoveBuyBackItem(0).ToArray())[..6];
        test.TakeSent();

        FailCommit(stored: false);
        session.Shop.Sell(stack.Uid, 5);
        Assert.That(test.TakeSent().Select(Convert.ToHexString).Count(hex => hex.StartsWith(removed)), Is.Zero);
        session.Shop.Sell(stack.Uid, 5);
        Assert.That(test.TakeSent().Select(Convert.ToHexString).Count(hex => hex.StartsWith(removed)), Is.EqualTo(1));
    }

    private void List(int amount) => new BlackMarketHandler { TableMetadata = test.TableMetadata, World = test.World }.Handle(session, TestGameSession.Packet(writer => {
        writer.WriteByte(2);
        writer.WriteLong(stack.Uid);
        writer.WriteLong(1000);
        writer.WriteInt(amount);
    }));

    private int Listed() {
        using var context = new Ms2Context(test.Options);
        return context.BlackMarketListing.Where(row => row.CharacterId == test.CharacterId).Sum(row => row.Quantity);
    }

    [Test]
    public void ARefusedListingLeavesItemAndDeposit([Values(5, 2)] int amount, [Values("rows", "commit")] string at) {
        Stop(at);
        List(amount);
        AssertAsBefore(Convert.ToHexString(BlackMarketPacket.Error(BlackMarketError.s_blackmarket_error_fail_register, 2).ToArray()));
        Assert.That(Listed(), Is.Zero);
    }

    [Test]
    public void AListingIsStoredWithItsDeposit([Values(5, 2)] int amount, [Values("", "answer")] string at) {
        Stop(at);
        List(amount);
        Assert.That(session.Currency.Meso, Is.LessThan(Mesos));
        Assert.That((BagCount(SoldId), StoredCount(SoldId), Listed()), Is.EqualTo((5 - amount, 5 - amount, amount)));
        Assert.That(test.StoredMeso(), Is.EqualTo(session.Currency.Meso));
        Assert.That(test.Mailed(SoldId), Is.Zero);
    }
}
