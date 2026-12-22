using System;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;
using Item = Maple2.Model.Game.Item;

namespace Maple2.Server.Tests.Database;

// StoredGift on MySQL: what is taken and what is given are one transaction, which the in-memory store cannot show. A
// write that fails after the given item's row is written leaves nothing of it in the database, and memory as it was.
// Runs only when MS2_TEST_GAME_DB holds the connection string of a scratch MySQL game database.
public class StoredGiftMySqlTests {
    private const int Ticket = 30000911;
    private const int Prize = 20000911;
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private Item ticket = null!;
    private Item prize = null!;
    private IDisposable? held;
    private StoreFaults faults = null!;

    // 3 tickets, one prize already in the bag (the given ones merge with it) and 500 mesos, all stored.
    private void Login() {
        if (Connection == null) {
            Assert.Ignore("a gift's rollback needs a real database: set MS2_TEST_GAME_DB");
        }
        faults = new StoreFaults();
        test = new TestGameSession(new DbContextOptionsBuilder().UseMySql(Connection, ServerVersion.AutoDetect(Connection))
            .AddInterceptors(faults.Interceptors).Options);
        held = GameStorage.HoldOwners(test.AccountId, test.CharacterId);
        ticket = test.Store(TestGameSession.Metadata(Ticket), amount: 3);
        prize = test.Store(TestGameSession.Metadata(Prize), amount: 1);
        test.Start();
        session.Currency.Meso = 500;
        Assume.That(session.SavePurchase(), Is.True, "the wallet stored before the gift");
        test.TakeSent();
    }

    [TearDown]
    public void TearDown() {
        DatabaseRequest<Ms2Context>.CommitFault = null;
        held?.Dispose();
        held = null;
    }

    // Two prizes for one ticket and 100 mesos.
    private bool Give(Func<GameStorage.Request, bool>? alsoSave = null) {
        Assert.That(session.Currency.TryTakeMeso(100, notify: false), Is.True);
        return StoredGift.Give(session, [session.Item.CreateItem(Prize, 1, 2)!], [(ticket.Uid, 1)], alsoSave,
            undo: () => session.Currency.ReturnMeso(100, notify: false));
    }

    // As the database has them: tickets, prizes of the character (bag and mail) and mesos.
    private (int, int, long) Stored() {
        using var context = new Ms2Context(test.Options);
        int Amount(int itemId) => context.Item.AsNoTracking().Where(row => row.ItemId == itemId && row.OwnerId == test.CharacterId).Sum(row => row.Amount);
        return (Amount(Ticket), Amount(Prize) + test.Mailed(Prize), test.StoredMeso());
    }

    private (int, int, long) InMemory() {
        int Amount(int itemId) => session.Item.Inventory.Find(itemId).Sum(item => item.Amount);
        return (Amount(Ticket), Amount(Prize), session.Currency.Meso);
    }

    // take: the ticket's row; mark: the store's own mark, the last write; refused and throws: the caller's rows.
    [TestCase("take")]
    [TestCase("mark")]
    [TestCase("refused")]
    [TestCase("throws")]
    [TestCase("commit")]
    public void AFailureAfterTheItemsRow_StoresNothing(string failure) {
        Login();
        bool rowWritten = false;
        // The given item's row, seen from inside the transaction.
        bool Seen(DbContext context) => rowWritten |= context.Set<Maple2.Database.Model.Item>().AsNoTracking()
            .Any(row => row.ItemId == Prize && row.Id != prize.Uid && row.OwnerId == test.CharacterId);
        if (failure == "take") {
            test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Item>()
                .Any(entry => entry.State == EntityState.Modified && entry.Entity.Id == ticket.Uid) && (Seen(context) || true);
        }
        if (failure == "mark") {
            faults.Statement = "store-mark";
            faults.OnStatement = context => Seen(context);
        }
        if (failure == "commit") {
            DatabaseRequest<Ms2Context>.CommitFault = after => {
                if (!after) {
                    DatabaseRequest<Ms2Context>.CommitFault = null;
                    throw new InvalidOperationException("the commit failed");
                }
            };
        }

        bool given = Give(alsoSave: _ => failure switch {
            "refused" => false,
            "throws" => throw new InvalidOperationException("the caller's row"),
            _ => true,
        });
        test.FailSave = null;
        faults.Statement = null;

        Assert.Multiple(() => {
            Assert.That(given, Is.False);
            if (failure is "take" or "mark") {
                Assert.That(rowWritten, Is.True, "the item's row was written before the failure");
            }
            Assert.That(Stored(), Is.EqualTo((3, 1, 500L)));
            Assert.That(InMemory(), Is.EqualTo((3, 1, 500L)));
        });

        // Nothing is left in the way of the next try, which a session save does not undo.
        Assert.That(Give(), Is.True);
        session.SavePurchase();
        Assert.That((Stored(), InMemory()), Is.EqualTo(((2, 3, 400L), (2, 3, 400L))));
    }

    // The commit's answer is lost but the transaction is stored: the mark says so, and the gift is handed over.
    [Test]
    public void ACommitWhoseAnswerIsLost_IsGiven() {
        Login();
        DatabaseRequest<Ms2Context>.CommitFault = after => {
            if (after) {
                DatabaseRequest<Ms2Context>.CommitFault = null;
                throw new InvalidOperationException("the commit's answer was lost");
            }
        };

        bool given = Give();

        Assert.Multiple(() => {
            Assert.That(given, Is.True);
            Assert.That(Stored(), Is.EqualTo((2, 3, 400L)));
            Assert.That(InMemory(), Is.EqualTo((2, 3, 400L)));
        });
    }
}
