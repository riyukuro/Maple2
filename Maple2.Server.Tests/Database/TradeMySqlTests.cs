using System;
using System.Linq;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// A finished trade on MySQL: both wallets and the item rows are one transaction, which the in-memory store cannot
// show. A write that fails in it, or a commit whose answer is lost, leaves the whole trade stored or nothing of it.
// Runs only when MS2_TEST_GAME_DB holds the connection string of a scratch MySQL game database.
public class TradeMySqlTests {
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");

    private TestGameSession giverTest = null!;
    private TestGameSession takerTest = null!;
    private GameSession giver => giverTest.Session;
    private GameSession taker => takerTest.Session;
    private DbContextOptions plain = null!;
    private IDisposable[] held = [];
    private Item item = null!;
    private TradeManager? trade;

    // The giver's item for the taker's 1000 mesos, both confirmed by the giver only. giverFirst: whose account id is
    // the lower one (its lock is taken first), the giver's or the taker's. offers: the taker's, one after the other.
    private void StartTrade(bool giverFirst = true, params long[] offers) {
        if (Connection == null) {
            Assert.Ignore("a trade's rollback needs a real database: set MS2_TEST_GAME_DB");
        }
        ServerVersion version = ServerVersion.AutoDetect(Connection);
        plain = new DbContextOptionsBuilder().UseMySql(Connection, version).Options;
        TestGameSession Make() => new(new DbContextOptionsBuilder().UseMySql(Connection, version).Options);
        TestGameSession low = Make();
        TestGameSession high = Make();
        (giverTest, takerTest) = giverFirst ? (low, high) : (high, low);
        held = new[] { giverTest, takerTest }.Select(test => GameStorage.HoldOwners(test.AccountId, test.CharacterId)).ToArray();
        ItemMetadata metadata = TestGameSession.Metadata(20000001, type: 2);
        item = giverTest.Store(metadata, amount: 3);
        takerTest.Register(metadata);
        foreach (TestGameSession test in new[] { giverTest, takerTest }) {
            test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { TradeMinMeso = 100, TradeMaxMeso = 1000000, TradeRequestDuration = 30 });
            test.Start();
        }
        taker.Currency.Meso = 5000;
        Assume.That(taker.SavePurchase() && giver.SavePurchase(), Is.True, "the wallets stored before the trade");
        trade = new TradeManager(giver, taker);
        giver.Trade = trade;
        taker.Trade = trade;
        trade.Acknowledge(taker);
        trade.Accept(taker);
        trade.AddItem(giver, item.Uid, 3, 0);
        foreach (long offer in offers.DefaultIfEmpty(1000)) {
            trade.SetMesos(taker, offer);
        }
        trade.Finalize(giver);
        trade.Finalize(taker);
        trade.Complete(giver);
        Assume.That(taker.Currency.Meso, Is.EqualTo(4000), "the offer is taken");
    }

    [TearDown]
    public void TearDown() {
        DatabaseRequest<Ms2Context>.CommitFault = null;
        trade?.Dispose();
        trade = null;
        foreach (IDisposable hold in held) {
            hold.Dispose();
        }
        held = [];
    }

    private long StoredMeso(GameSession session) {
        using var context = new Ms2Context(plain);
        return context.Character.AsNoTracking().Single(row => row.Id == session.CharacterId).Currency.Meso;
    }

    private long StoredOwner() {
        using var context = new Ms2Context(plain);
        return context.Item.AsNoTracking().Single(row => row.Id == item.Uid).OwnerId;
    }

    private static bool Ended(GameSession session) =>
        (int) typeof(Maple2.Server.Core.Network.Session).GetField("disconnecting", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)! == 1;

    // A purchase whose end is unknown ends the session on another thread, once the handler is over.
    private static bool Ends(GameSession session) => System.Threading.SpinWait.SpinUntil(() => Ended(session), TimeSpan.FromSeconds(10));

    // The trade's own commit, the first one made after this, throws.
    private static void ThrowOnCommit(bool afterIt) {
        DatabaseRequest<Ms2Context>.CommitFault = after => {
            if (after == afterIt) {
                DatabaseRequest<Ms2Context>.CommitFault = null;
                throw new InvalidOperationException("the commit's answer was lost");
            }
        };
    }

    private void AssertTraded(bool traded) {
        Assert.Multiple(() => {
            Assert.That((StoredMeso(giver), StoredMeso(taker)), Is.EqualTo(traded ? (1000L, 4000L) : (0L, 5000L)), "stored wallets");
            Assert.That(StoredOwner(), Is.EqualTo(traded ? taker.CharacterId : giver.CharacterId), "stored owner");
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Complete_IsStored(bool giverFirst) {
        StartTrade(giverFirst);

        trade!.Complete(taker);

        AssertTraded(true);
        Assert.That((giver.Currency.Meso, taker.Currency.Meso), Is.EqualTo((1000L, 4000L)));
        Assert.That(giver.SavePurchase() && taker.SavePurchase(), Is.True, "both sessions store on");
        AssertTraded(true);
    }

    // A save while the trade is open: the offer is still the taker's in the database, so a server that stops then loses
    // nothing. Before, the stored wallet was short of it.
    [Test]
    public void ASaveDuringTheTrade_StoresTheOfferedMesos([Values("finished", "cancelled")] string end, [Values] bool lowered) {
        StartTrade(true, lowered ? [3000, 1000] : [1000]);
        Assert.That(taker.TrySavePurchase(db => db.SavePlayer(taker.Player)), Is.True);
        Assert.That((taker.Currency.Meso, StoredMeso(taker)), Is.EqualTo((4000L, 5000L)), "out of the hand, not out of the database");

        if (end == "finished") {
            trade!.Complete(taker);
        } else {
            trade!.Cancel(taker);
        }

        AssertTraded(end == "finished");
        Assert.That(taker.Currency.Meso, Is.EqualTo(end == "finished" ? 4000 : 5000));
        Assert.That(taker.TrySavePurchase(db => db.SavePlayer(taker.Player)) && giver.SavePurchase(), Is.True);
        AssertTraded(end == "finished");
    }

    // The item rows are the transaction's last write: refused, the wallets written before them are not stored either.
    [TestCase(true)]
    [TestCase(false)]
    public void Complete_TheItemWriteFails_StoresNothing(bool giverFirst) {
        StartTrade(giverFirst);
        long takerId = taker.CharacterId;
        Func<DbContext, bool> fail = context => {
            bool moves = context.ChangeTracker.Entries<Maple2.Database.Model.Item>()
                .Any(entry => entry.State == EntityState.Modified && entry.Entity.OwnerId == takerId);
            if (moves) {
                // What the database holds while the write is refused: neither wallet of the open transaction.
                AssertTraded(false);
            }
            return moves;
        };
        giverTest.FailSave = fail;
        takerTest.FailSave = fail;

        trade!.Complete(taker);

        giverTest.FailSave = null;
        takerTest.FailSave = null;
        AssertTraded(false);
        Assert.That((giver.Currency.Meso, taker.Currency.Meso), Is.EqualTo((0L, 5000L)));
        Assert.That(giver.Item.Inventory.Get(item.Uid)?.Amount, Is.EqualTo(3));
        Assert.That(giver.SavePurchase() && taker.SavePurchase(), Is.True, "both sessions store on");
    }

    // The commit throws: the mark tells whether it was kept.
    [TestCase(true)]
    [TestCase(false)]
    public void Complete_TheCommitThrows(bool kept) {
        StartTrade();
        ThrowOnCommit(afterIt: kept);

        trade!.Complete(taker);

        AssertTraded(kept);
        Assert.That((giver.Currency.Meso, taker.Currency.Meso), Is.EqualTo(kept ? (1000L, 4000L) : (0L, 5000L)));
        Assert.That(Ended(giver) || Ended(taker), Is.False);
    }

    // Whether the commit was kept cannot be read: both sessions end, and nothing is written over what the database
    // holds. Before, the cancelled trade wrote the item back to its giver, who kept it and the mesos paid for it, or
    // the taker's offer was taken with no item and never given back.
    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(false, false)]
    public void Complete_TheEndIsUnknown_LeavesWhatIsStored(bool kept, bool giverFirst) {
        StartTrade(giverFirst);
        ThrowOnCommit(afterIt: kept);
        foreach (GameSession session in new[] { giver, taker }) {
            session.MarkReadFault = () => throw new InvalidOperationException("the mark cannot be read");
        }

        trade!.Complete(taker);

        AssertTraded(kept);
        Assert.Multiple(() => {
            Assert.That(Ends(giver) && Ends(taker), Is.True, "both sessions end");
            Assert.That(giver.SavePurchase() || taker.SavePurchase() || giver.SessionSave() || taker.SessionSave(), Is.False, "nothing more is stored");
        });
        AssertTraded(kept);
    }

    // A player whose account another entry has claimed since: neither side stores, whichever of the two it is.
    [TestCase(true)]
    [TestCase(false)]
    public void Complete_AClaimedAccount_StoresNothing(bool claimGiver) {
        StartTrade();
        using (GameStorage.Request db = giverTest.Storage.Context()) {
            db.ClaimSession(claimGiver ? giverTest.AccountId : takerTest.AccountId);
        }

        trade!.Complete(taker);

        AssertTraded(false);
    }
}
