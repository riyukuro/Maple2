using System;
using System.Linq;
using System.Reflection;
using Grpc.Core;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// A black market buy on MySQL: the buyer's wallet, the listing's count, the item and both mails are one transaction
// (the purchase save), which the in-memory store cannot show. A throw after the buy's rows are written (before the
// commit) leaves none of them stored: the listing keeps its count, no mail, the stored wallet still holds the price.
// Each point of failure is one test: before the count is taken, after it, after the mails, a commit without an answer,
// and a World that fails once the sale is stored.
// Runs only when MS2_TEST_GAME_DB holds the connection string of a scratch MySQL game database.
public class BlackMarketPurchaseMySqlTests {
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");
    private const int ItemId = 20000005;
    private const long Price = 300;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private DbContextOptions plain = null!;
    private readonly StoreFaults faults = new();
    private IDisposable? held;
    private long sellerAccount;
    private long seller;
    private long listingId;

    [SetUp]
    public void SetUp() {
        if (Connection == null) {
            Assert.Ignore("the purchase save's rollback needs a real database: set MS2_TEST_GAME_DB");
        }
        ServerVersion version = ServerVersion.AutoDetect(Connection);
        plain = new DbContextOptionsBuilder().UseMySql(Connection, version).Options;
        // The listing ids start where the migration starts them (a schema made from the model starts at 1): an item row
        // names its owner by id alone, so a mail and a listing must not have the same one.
        using (var context = new Ms2Context(plain)) {
            context.Database.ExecuteSqlRaw("ALTER TABLE `black-market-listing` AUTO_INCREMENT = 110000000000");
        }
        test = new TestGameSession(new DbContextOptionsBuilder().UseMySql(Connection, version).AddInterceptors(faults.Interceptors).Options);
        ItemMetadata metadata = TestGameSession.Metadata(ItemId);
        test.Register(metadata);
        // As a session that took the account lock at its entry (GameSession.EnterServer).
        held = GameStorage.HoldOwners(test.AccountId, test.CharacterId);
        test.Start();
        session.Currency.Meso = 5000;
        Assume.That(session.SavePurchase(), Is.True, "the wallet stored before the buy");
        test.TakeSent();
        // The seller: an account and character of their own.
        var other = new TestGameSession(plain);
        sellerAccount = other.AccountId;
        seller = other.CharacterId;

        Item item;
        using (GameStorage.Request db = test.Storage.Context()) {
            item = db.CreateItem(0, new Item(metadata, amount: 4)) ?? throw new InvalidOperationException("item row not created");
        }
        using (GameStorage.Request db = test.Storage.Context()) {
            listingId = (db.CreateBlackMarketingListing(new BlackMarketListing(item) {
                AccountId = sellerAccount,
                CharacterId = seller,
                Deposit = 10,
                ExpiryTime = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds(),
                Price = Price,
                Quantity = 4,
            }) ?? throw new InvalidOperationException("listing row not created")).Id;
        }
    }

    [TearDown]
    public void TearDown() {
        GameStorage.Request.OnBuyStored = null;
        DatabaseRequest<Ms2Context>.CommitFault = null;
        faults.Statement = null;
        held?.Dispose();
        held = null;
        if (Connection == null) {
            return;
        }
        using var context = new Ms2Context(plain);
        // The items too: the next test's listing gets the same id (SetUp), and would own what is left here.
        long[] owners = context.Mail.AsNoTracking().Where(mail => mail.ReceiverId == seller || mail.ReceiverId == test.CharacterId)
            .Select(mail => mail.Id).ToArray();
        context.Item.Where(item => item.OwnerId == listingId || owners.Contains(item.OwnerId)).ExecuteDelete();
        context.Mail.Where(mail => mail.ReceiverId == seller || mail.ReceiverId == test.CharacterId).ExecuteDelete();
        context.BlackMarketListing.Where(listing => listing.AccountId == sellerAccount).ExecuteDelete();
    }

    private void Buy(int quantity) {
        new BlackMarketHandler { TableMetadata = test.TableMetadata, World = test.World }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(5);
            writer.WriteLong(listingId);
            writer.WriteInt(quantity);
        }));
    }

    // (stored wallet, the listing's stored count, the buyer's and the seller's mails)
    private (long Meso, int? Quantity, int Mails) Stored() {
        using var context = new Ms2Context(plain);
        long meso = context.Character.AsNoTracking().Single(row => row.Id == test.CharacterId).Currency.Meso;
        int? quantity = context.BlackMarketListing.AsNoTracking().Where(row => row.Id == listingId).Select(row => (int?) row.Quantity).SingleOrDefault();
        int mails = context.Mail.AsNoTracking().Count(mail => mail.ReceiverId == seller || mail.ReceiverId == test.CharacterId);
        return (meso, quantity, mails);
    }

    // The buy stores the wallet with the sale: the price is out of the stored wallet at once.
    [Test]
    public void Buy_StoresTheWalletWithTheSale() {
        Buy(1);

        Assert.That(session.Currency.Meso, Is.EqualTo(5000 - Price));
        Assert.That(Stored(), Is.EqualTo((5000 - Price, (int?) 3, 2)));
    }

    // A throw after the buy's rows are written, before the purchase save commits: all of it is rolled back, the
    // price comes back to the session's wallet, and the answer is the one of a buy the server could not make.
    [Test]
    public void Buy_AThrowBeforeTheCommitStoresNothing() {
        GameStorage.Request.OnBuyStored = id => {
            if (id == listingId) {
                throw new InvalidOperationException("before the commit");
            }
        };

        Buy(1);
        GameStorage.Request.OnBuyStored = null;

        Assert.That(session.Currency.Meso, Is.EqualTo(5000));
        Assert.That(Stored(), Is.EqualTo((5000L, (int?) 4, 0)));
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] {
            Convert.ToHexString(BlackMarketPacket.Error(BlackMarketError.s_blackmarket_error_purchase_count, 5, listingId).ToArray()),
        }));

        Buy(1);
        Assert.That(Stored(), Is.EqualTo((5000 - Price, (int?) 3, 2)));
    }

    private bool Ends() => System.Threading.SpinWait.SpinUntil(() =>
        (int) typeof(Maple2.Server.Core.Network.Session).GetField("disconnecting", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)! == 1,
        TimeSpan.FromSeconds(10));

    // The items mailed to the buyer and left on the listing: always the four that were listed.
    private (int Mailed, int Listed) Items() {
        using var context = new Ms2Context(plain);
        long[] mails = context.Mail.AsNoTracking().Where(mail => mail.ReceiverId == test.CharacterId).Select(mail => mail.Id).ToArray();
        int mailed = context.Item.AsNoTracking().Where(item => item.ItemId == ItemId && mails.Contains(item.OwnerId)).Sum(item => item.Amount);
        int listed = context.Item.AsNoTracking().Where(item => item.ItemId == ItemId && item.OwnerId == listingId).Sum(item => item.Amount);
        return (mailed, listed);
    }

    private void AssertNothingBought() {
        Assert.Multiple(() => {
            Assert.That(session.Currency.Meso, Is.EqualTo(5000));
            Assert.That(Stored(), Is.EqualTo((5000L, (int?) 4, 0)));
            Assert.That(Items(), Is.EqualTo((0, 4)));
            Assert.That(test.World.BlackMarketRequests, Is.Empty, "the world is told of a sale only once it is stored");
        });
    }

    // The buy that is sent again after a failure goes through once.
    private void AssertTheNextBuyIsOne() {
        Buy(1);
        Assert.Multiple(() => {
            Assert.That(session.Currency.Meso, Is.EqualTo(5000 - Price));
            Assert.That(Stored(), Is.EqualTo((5000 - Price, (int?) 3, 2)));
            Assert.That(Items(), Is.EqualTo((1, 3)));
        });
    }

    // Before the listing changes: the statement that takes the count fails.
    [Test]
    public void Buy_AFailureBeforeTheCountIsTakenStoresNothing() {
        faults.Statement = "UPDATE `black-market-listing`";
        int reached = 0;
        faults.OnStatement = _ => reached++;

        Buy(1);
        faults.Statement = null;

        Assert.That(reached, Is.GreaterThan(0));
        AssertNothingBought();
        AssertTheNextBuyIsOne();
    }

    // After the count is taken, at the first row written after it: the two mails.
    [Test]
    public void Buy_AFailureAfterTheCountIsTakenStoresNothing() {
        int reached = 0;
        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Mail>().Any(entry => entry.State == EntityState.Added)
                                   && ++reached > 0;

        Buy(1);
        test.FailSave = null;

        Assert.That(reached, Is.GreaterThan(0));
        AssertNothingBought();
        AssertTheNextBuyIsOne();
    }

    // After the mails are written, at the item's move into the buyer's.
    [Test]
    public void Buy_AFailureAfterTheMailsStoresNothing() {
        int reached = 0;
        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Mail>().Any(entry => entry.State == EntityState.Unchanged)
                                   && context.ChangeTracker.Entries<Maple2.Database.Model.Item>().Any(entry => entry.State == EntityState.Added)
                                   && ++reached > 0;

        Buy(1);
        test.FailSave = null;

        Assert.That(reached, Is.GreaterThan(0));
        AssertNothingBought();
        AssertTheNextBuyIsOne();
    }

    // The commit throws. It landed: the buy is kept and answered as one, without a refund. It did not: nothing is
    // bought and the price is back.
    [TestCase(true)]
    [TestCase(false)]
    public void Buy_ACommitWithoutAnAnswerIsSettledByWhatIsStored(bool landed) {
        DatabaseRequest<Ms2Context>.CommitFault = after => {
            if (after == landed) {
                DatabaseRequest<Ms2Context>.CommitFault = null;
                throw new InvalidOperationException("the commit's answer was lost");
            }
        };

        if (landed) {
            AssertTheNextBuyIsOne();
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Does.Contain(Convert.ToHexString(BlackMarketPacket.Purchase(listingId, 1).ToArray())));
        } else {
            Buy(1);
            AssertNothingBought();
            AssertTheNextBuyIsOne();
        }
    }

    // The commit throws and the database cannot be asked whether it landed: the session ends and stores nothing more,
    // so the price that went back to its memory is never written over the sale.
    [Test]
    public void Buy_AnUnknownEndNeverStoresTheRefund() {
        DatabaseRequest<Ms2Context>.CommitFault = after => {
            if (after) {
                DatabaseRequest<Ms2Context>.CommitFault = null;
                throw new InvalidOperationException("the commit's answer was lost");
            }
        };
        session.MarkReadFault = () => throw new InvalidOperationException("the mark cannot be read");

        Buy(1);

        Assert.That(Ends(), Is.True);
        Assert.That(session.SavePurchase(), Is.False);
        Buy(1);
        Assert.Multiple(() => {
            Assert.That(Stored(), Is.EqualTo((5000 - Price, (int?) 3, 2)), "paid once, one bought");
            Assert.That(Items(), Is.EqualTo((1, 3)));
        });
    }

    // The World hears of the sale after it is stored: its error, a lost answer or none at all neither gives the price
    // back nor takes the item.
    [TestCase("error")]
    [TestCase("unavailable")]
    [TestCase("deadline")]
    public void Buy_AWorldThatFailsAfterTheSaleChangesNothing(string answer) {
        test.World.BlackMarketReply = _ => answer switch {
            "error" => new Maple2.Server.World.Service.BlackMarketResponse { Error = (int) BlackMarketError.s_blackmarket_error_close },
            "unavailable" => throw new RpcException(new Status(StatusCode.Unavailable, "no world")),
            _ => throw new RpcException(new Status(StatusCode.DeadlineExceeded, "no answer")),
        };

        AssertTheNextBuyIsOne();

        Assert.That(test.World.BlackMarketRequests, Has.Count.EqualTo(1));
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Does.Contain(Convert.ToHexString(BlackMarketPacket.Purchase(listingId, 1).ToArray())));
    }
}
