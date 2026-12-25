using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Game;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// The counts of a limited Meret Market product on MySQL: two buys at the same moment cannot both take the last one, and
// a purchase that is not stored gives its count back. Runs only when MS2_TEST_GAME_DB is set.
public class MeretMarketLimitMySqlTests : MySqlSessionTests {
    private const int Product = 3000147;
    private const int StockProduct = 1_900_000_000; // no shop's id: its count is all buyers'
    private const long Now = 1_800_000_000;

    [SetUp]
    public void SetUp() {
        Login();
        Start();
    }

    [TearDown]
    public void TearDown() {
        if (test == null!) {
            return;
        }
        using var context = new Ms2Context(test.Options);
        context.MeretMarketBuyCount.Where(row => row.OwnerId == test.AccountId || row.MarketId == StockProduct).ExecuteDelete();
    }

    private MeretMarketTake Take(int limit, long windowStart = long.MinValue) => new(CashBuyLimitType.Account, test.AccountId, Product, limit, windowStart);

    private bool Buy(MeretMarketTake take, long now = Now, bool stored = true) => session.TrySavePurchase(db =>
        db.TakeMeretMarketBuys([take], now, out _) && stored);

    private int Count(int product = Product) {
        using GameStorage.Request db = test.Storage.Context();
        return db.GetMeretMarketBuys(test.AccountId, test.CharacterId).Where(row => row.MarketId == product).Select(row => row.Count).SingleOrDefault();
    }

    [Test]
    public void ARefusedBuy_LeavesTheCount() {
        Assert.That(Buy(Take(2)), Is.True);
        Assert.That(Buy(Take(2)), Is.True);

        Assert.That(Buy(Take(2)), Is.False);
        Assert.That(Count(), Is.EqualTo(2));
    }

    [Test]
    public void ABuyThatIsNotStored_GivesItsCountBack() {
        Assert.That(Buy(Take(1), stored: false), Is.False);

        Assert.That(Count(), Is.Zero);
        Assert.That(Buy(Take(1)), Is.True);
    }

    [Test]
    public void ACountFromBeforeTheWindow_StartsAgain() {
        Assert.That(Buy(Take(1)), Is.True);
        Assert.That(Buy(Take(1, Now), Now + 5), Is.False, "in the window");

        Assert.That(Buy(Take(1, Now + 1), Now + 10), Is.True);
        Assert.That(Count(), Is.EqualTo(1));
    }

    [Test]
    public void AnOlderBuyStoredLater_DoesNotStartTheCountAgain() {
        Assert.That(Buy(Take(2, Now), Now + 5), Is.True);
        Assert.That(Buy(Take(2, Now - 86400), Now - 1), Is.True);

        Assert.That(Buy(Take(2, Now), Now + 10), Is.False);
        Assert.That(Count(), Is.EqualTo(2));
    }

    // The first buy has taken the last one and has not committed yet; the second one waits for it and is refused. The
    // stock of a limited set is one count for all buyers.
    [TestCase(false)]
    [TestCase(true)]
    public async Task TwoBuysAtTheSameMoment_OnlyOneIsTaken(bool stock) {
        MeretMarketTake last = stock ? new MeretMarketTake(CashBuyLimitType.None, 0, StockProduct, 1, long.MinValue) : Take(1);
        using var taken = new ManualResetEventSlim();
        using var commit = new ManualResetEventSlim();
        Task<bool> first = Task.Run(() => {
            using GameStorage.Request db = test.Storage.Context();
            db.BeginTransaction();
            bool ok = db.TakeMeretMarketBuys([last], Now, out _);
            taken.Set();
            commit.Wait(TimeSpan.FromSeconds(20));
            return ok && db.Commit();
        });
        Assert.That(taken.Wait(TimeSpan.FromSeconds(20)), Is.True);
        Task<bool> second = Task.Run(() => Buy(last));

        await Task.Delay(500);
        Assert.That(second.IsCompleted, Is.False, "the second buy waits for the first one's row");
        commit.Set();

        Assert.That(await first, Is.True);
        Assert.That(await second, Is.False);
        Assert.That(Count(last.MarketId), Is.EqualTo(1));
    }
}
