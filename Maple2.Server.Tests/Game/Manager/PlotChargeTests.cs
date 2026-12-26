using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Storage;
using Caching;
using Maple2.Database.Context;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;
using Maple2.Tools;

namespace Maple2.Server.Tests.Game.Manager;

// Buying and extending an outdoor plot take the contract or extension cost before the plot row is saved and give it
// back when the save fails: a buy whose row is gone or taken costs nothing and leaves the home's outdoor plot as it
// was, and an extension whose save fails costs nothing. Each case runs with a meso and a meret cost. The map, plot
// and costs are made up.
public class PlotChargeTests {
    private const int MapId = 2000901, PlotNumber = 7, Mesos = 90000001, Merets = 90000004;

    private TestGameSession test = null!;

    private static long Money(GameSession session, int currency) => currency == Mesos ? session.Currency.Meso : session.Currency.Meret;

    private (GameSession Session, Plot Plot) Start(int currency, bool row = true, long rowOwner = 0, DateTimeOffset expiry = default,
        int contract = 1000, int extension = 400, int type = 0) {
        test = new TestGameSession();
        GameSession session = test.Start();
        session.Housing.InitNewHome("home", null);
        var cost = new UgcMapGroup.Cost(contract, currency, 30);
        var metadata = new UgcMapGroup(PlotNumber, 0, type, cost, new UgcMapGroup.Cost(extension, currency, 30), new UgcMapGroup.Limits(0, 0, 0, 0, 0, 0));
        // The storage turns a saved row into a plot through the map's UGC metadata.
        var ugcMaps = (LRUCache<int, UgcMapMetadata>) typeof(MapMetadataStorage)
            .GetField("UgcCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(test.MapMetadata)!;
        ugcMaps.AddReplace(MapId, new UgcMapMetadata(MapId, new Dictionary<int, UgcMapGroup> { [PlotNumber] = metadata }));
        long id = 0;
        if (row) {
            using var context = new Ms2Context(test.Options);
            var model = new Maple2.Database.Model.UgcMap { MapId = MapId, Number = PlotNumber, Indoor = false, OwnerId = rowOwner, ExpiryTime = expiry };
            context.UgcMap.Add(model);
            context.SaveChanges();
            id = model.Id;
        }
        test.EnterMap(TestGameSession.Map(MapId));
        var plot = new Plot(metadata) { Id = row ? id : 999_999, MapId = MapId, Number = PlotNumber };
        session.Field!.Plots[PlotNumber] = plot;
        session.Currency.Meso = 5000;
        session.Currency.Meret = 5000;
        test.TakeSent();
        return (session, plot);
    }

    [TestCase(Mesos)]
    [TestCase(Merets)]
    public void BuyPlot_WithoutMoney_ChargesNothing(int currency) {
        (GameSession session, _) = Start(currency);
        session.Currency.Meso = 999;
        session.Currency.Meret = 999;

        Assert.That(session.Housing.BuyPlot(PlotNumber), Is.False);
        Assert.That(Money(session, currency), Is.EqualTo(999));
    }

    // The row is taken (bought on another channel) though this field still shows the plot open: the cost taken
    // before the save is given back in the same currency, and the other currency is not touched.
    [TestCase(Mesos)]
    [TestCase(Merets)]
    public void BuyPlot_RowTakenElsewhere_RefundsTheCost(int currency) {
        (GameSession session, _) = Start(currency, rowOwner: 4242);

        Assert.That(session.Housing.BuyPlot(PlotNumber), Is.False);
        Assert.That(session.Currency.Meso, Is.EqualTo(5000));
        Assert.That(session.Currency.Meret, Is.EqualTo(5000));
        Assert.That(session.Player.Value.Home.Outdoor, Is.Null);
    }

    // A buy that is saved takes the cost once.
    [TestCase(Mesos)]
    [TestCase(Merets)]
    public void BuyPlot_Saved_ChargesOnce(int currency) {
        (GameSession session, _) = Start(currency, expiry: DateTimeOffset.UtcNow.AddDays(-1));

        Assert.That(session.Housing.BuyPlot(PlotNumber), Is.True);
        Assert.That(Money(session, currency), Is.EqualTo(4000));
        Assert.That(Money(session, currency == Mesos ? Merets : Mesos), Is.EqualTo(5000));
        Assert.That(session.Player.Value.Home.Outdoor?.OwnerId, Is.EqualTo(session.AccountId));
    }

    // The wallet the database holds for the currency (mesos on the character row, merets on the account row).
    private long StoredMoney(int currency) {
        using var context = new Ms2Context(test.Options);
        return currency == Mesos
            ? context.Character.AsNoTracking().Single(row => row.Id == test.CharacterId).Currency.Meso
            : context.Account.AsNoTracking().Single(row => row.Id == test.AccountId).Currency.Meret;
    }

    // The cost is stored with the plot row (one purchase store): left to the next session save, a crash after the
    // plot row was written kept the plot unpaid.
    [TestCase(Mesos)]
    [TestCase(Merets)]
    public void BuyPlot_Saved_StoresTheCostWithThePlot(int currency) {
        (GameSession session, _) = Start(currency, expiry: DateTimeOffset.UtcNow.AddDays(-1));

        Assert.That(session.Housing.BuyPlot(PlotNumber), Is.True);
        Assert.That(StoredMoney(currency), Is.EqualTo(4000));
    }

    // A buy whose plot row is not written takes nothing (the in-memory store has no rollback: the stored wallet is
    // checked on MySQL, PlotPurchaseMySqlTests).
    [TestCase(Mesos)]
    [TestCase(Merets)]
    public void BuyPlot_FailedPlotSave_TakesNothing(int currency) {
        (GameSession session, Plot plot) = Start(currency, expiry: DateTimeOffset.UtcNow.AddDays(-1));
        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.UgcMap>().Any(entry => entry.State == EntityState.Modified);

        Assert.That(session.Housing.BuyPlot(PlotNumber), Is.False);
        test.FailSave = null;
        using var context = new Ms2Context(test.Options);
        Assert.Multiple(() => {
            Assert.That(Money(session, currency), Is.EqualTo(5000));
            Assert.That(session.Player.Value.Home.Outdoor, Is.Null);
            Assert.That(context.UgcMap.AsNoTracking().Single(row => row.Id == plot.Id).OwnerId, Is.Zero);
        });
    }

    [TestCase(Mesos)]
    [TestCase(Merets)]
    public void BuyPlot_NoRow_RefundsTheCost(int currency) {
        (GameSession session, _) = Start(currency, row: false);

        Assert.That(session.Housing.BuyPlot(PlotNumber), Is.False);
        Assert.That(session.Currency.Meso, Is.EqualTo(5000));
        Assert.That(session.Currency.Meret, Is.EqualTo(5000));
        Assert.That(session.Player.Value.Home.Outdoor, Is.Null);
    }

    // The player's plot, 10 days before its expiry (an extension is open within 30 days of it). A failed save gives
    // the cost back and leaves the expiry; a save that works takes it once.
    [TestCase(Mesos)]
    [TestCase(Merets)]
    public void ExtendPlot_RefundsTheCost_WhenTheSaveFails(int currency) {
        DateTimeOffset expiry = DateTimeOffset.UtcNow.AddDays(10);
        (GameSession session, Plot plot) = Start(currency, expiry: expiry);
        // The row is the player's: an extension is saved only for the owner the row has.
        using (var context = new Ms2Context(test.Options)) {
            context.UgcMap.Single(row => row.Id == plot.Id).OwnerId = session.AccountId;
            context.SaveChanges();
        }
        plot.OwnerId = session.AccountId;
        plot.ExpiryTime = expiry.ToUnixTimeSeconds();
        session.Housing.SetPlot(plot);

        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.UgcMap>().Any();
        session.Housing.ExtendPlot();
        Assert.That(session.Currency.Meso, Is.EqualTo(5000));
        Assert.That(session.Currency.Meret, Is.EqualTo(5000));
        Assert.That(session.Player.Value.Home.Outdoor!.ExpiryTime, Is.EqualTo(expiry.ToUnixTimeSeconds()));

        test.FailSave = null;
        session.Housing.ExtendPlot();
        Assert.That(Money(session, currency), Is.EqualTo(4600));
        Assert.That(StoredMoney(currency), Is.EqualTo(4600));
        Assert.That(Money(session, currency == Mesos ? Merets : Mesos), Is.EqualTo(5000));
        Assert.That(session.Player.Value.Home.Outdoor!.ExpiryTime, Is.GreaterThan(expiry.AddDays(29).ToUnixTimeSeconds()));
    }

    // Under a sale event (28% off) a plot of 5000 costs 3600; in single floats it was 3601.
    [TestCase(Mesos)]
    [TestCase(Merets)]
    public void BuyPlot_InASale_CostsTheExactPrice(int currency) {
        (GameSession session, _) = Start(currency, expiry: DateTimeOffset.UtcNow.AddDays(-1), contract: 5000);
        test.AddEvent(1, GameEventType.UGCMapContractSale, new UGCMapContractSale(2800));

        Assert.That(session.Housing.BuyPlot(PlotNumber), Is.True);
        Assert.That((Money(session, currency), StoredMoney(currency)), Is.EqualTo((1400L, 1400L)));
    }

    // Two sales at once: KMS2 shows the price of the higher one, the global client that of the one that started last.
    [Test]
    public void BuyPlot_InTwoSales_CostsWhatTheClientShows() {
        (GameSession session, _) = Start(Mesos, expiry: DateTimeOffset.UtcNow.AddDays(-1));
        test.AddEvent(1, GameEventType.UGCMapContractSale, new UGCMapContractSale(5000), start: DateTime.Now.AddDays(-9));
        test.AddEvent(2, GameEventType.UGCMapContractSale, new UGCMapContractSale(1000), start: DateTime.Now.AddDays(-2));

        Assert.That(session.Housing.BuyPlot(PlotNumber), Is.True);
        Assert.That(Money(session, Mesos), Is.EqualTo(ClientVersion.IsGms2 ? 4100 : 4500));
    }

    // The global client has no door to an apartment on any of its maps: a house of them is not sold as one plot.
    [Test]
    public void BuyPlot_OfAHouseOfApartments_IsRefusedInGlobalMode() {
        (GameSession session, _) = Start(Mesos, expiry: DateTimeOffset.UtcNow.AddDays(-1), type: 3);

        Assert.That(session.Housing.BuyPlot(PlotNumber), Is.EqualTo(!ClientVersion.IsGms2));
        Assert.That(Money(session, Mesos), Is.EqualTo(ClientVersion.IsGms2 ? 5000 : 4000));
    }

    [TestCase(Mesos)]
    [TestCase(Merets)]
    public void ExtendPlot_InASale_CostsTheExactPrice(int currency) {
        DateTimeOffset expiry = DateTimeOffset.UtcNow.AddDays(10);
        (GameSession session, Plot plot) = Start(currency, rowOwner: 0, expiry: expiry, extension: 5000);
        using (var context = new Ms2Context(test.Options)) {
            context.UgcMap.Single(row => row.Id == plot.Id).OwnerId = session.AccountId;
            context.SaveChanges();
        }
        plot.OwnerId = session.AccountId;
        plot.ExpiryTime = expiry.ToUnixTimeSeconds();
        session.Housing.SetPlot(plot);
        test.AddEvent(1, GameEventType.UGCMapExtensionSale, new UGCMapExtensionSale(2800));

        session.Housing.ExtendPlot();
        Assert.That((Money(session, currency), StoredMoney(currency)), Is.EqualTo((1400L, 1400L)));
    }

    // An extension is taken within 30 days of the expiry (s_ugcmap_not_extension_date before). The check took the
    // expiry as the server's local time less the UTC clock, off by the server's UTC offset: west of UTC a plot an hour
    // past the 30 days was extended, east of it one an hour inside them was refused.
    [TestCase(-1, true)]
    [TestCase(1, false)]
    public void ExtendPlot_OnlyWithin30DaysOfTheExpiry(int hoursPast30Days, bool extended) {
        Assume.That(TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow), Is.Not.EqualTo(TimeSpan.Zero), "the host is on UTC");
        DateTimeOffset expiry = DateTimeOffset.UtcNow.AddDays(30).AddHours(hoursPast30Days);
        (GameSession session, Plot plot) = Start(Mesos, expiry: expiry);
        using (var context = new Ms2Context(test.Options)) {
            context.UgcMap.Single(row => row.Id == plot.Id).OwnerId = session.AccountId;
            context.SaveChanges();
        }
        plot.OwnerId = session.AccountId;
        plot.ExpiryTime = expiry.ToUnixTimeSeconds();
        session.Housing.SetPlot(plot);

        session.Housing.ExtendPlot();
        Assert.That(session.Currency.Meso, Is.EqualTo(extended ? 4600 : 5000));
        Assert.That(session.Player.Value.Home.Outdoor!.ExpiryTime > expiry.ToUnixTimeSeconds(), Is.EqualTo(extended));
    }

    // A plot a day past its expiry is not forfeited (World takes an expired plot back, and the storage refuses it):
    // the player gets the expiry error, not a database error, and the row stays.
    [Test]
    public void ForfeitPlot_Expired_IsRefused() {
        DateTimeOffset expiry = DateTimeOffset.UtcNow.AddDays(-1);
        (GameSession session, Plot plot) = Start(Mesos, rowOwner: 0, expiry: expiry);
        using (var context = new Ms2Context(test.Options)) {
            context.UgcMap.Single(row => row.Id == plot.Id).OwnerId = session.AccountId;
            context.SaveChanges();
        }
        plot.OwnerId = session.AccountId;
        plot.ExpiryTime = expiry.ToUnixTimeSeconds();
        session.Housing.SetPlot(plot);
        test.TakeSent();

        Assert.That(session.Housing.ForfeitPlot(), Is.Null);
        Assert.That(test.TakeSent().Select(Convert.ToHexString),
            Is.EqualTo(new[] { Convert.ToHexString(CubePacket.Error(UgcMapError.s_ugcmap_not_extension_date).ToArray()) }));
        using var check = new Ms2Context(test.Options);
        Assert.That(check.UgcMap.Single(row => row.Id == plot.Id).OwnerId, Is.EqualTo(session.AccountId));
    }
}
