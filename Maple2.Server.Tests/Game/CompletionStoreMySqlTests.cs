using System;
using System.Diagnostics;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Database;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// CompletionStoreTests again on MySQL, where a store is one transaction (the in-memory store ignores them), and the
// store stopped at each of its points: what is in the database then is all of the completion or nothing. Runs only when
// MS2_TEST_GAME_DB holds the connection string of a scratch MySQL game database.
public class CompletionStoreMySqlTests : CompletionStoreTests {
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");
    private StoreFaults faults = null!;

    [SetUp]
    public void RequireDatabase() {
        if (Connection == null) {
            Assert.Ignore("a store's rollback needs a real database: set MS2_TEST_GAME_DB");
        }
        faults = new StoreFaults();
    }

    [TearDown]
    public void NoFault() => DatabaseRequest<Ms2Context>.CommitFault = null;

    protected override TestGameSession NewSession() =>
        new(new DbContextOptionsBuilder().UseMySql(Connection!, ServerVersion.AutoDetect(Connection!)).AddInterceptors(faults.Interceptors).Options);

    // character: refused at the character's row; fame: at the fame's, after the character's is written; mark: at the
    // store's mark, after everything; commit: at the commit.
    [TestCase("character")]
    [TestCase("fame")]
    [TestCase("mark")]
    [TestCase("commit")]
    public void AStopBeforeTheCommit_StoresNothing(string stop) {
        Login(Awakening());
        HoldQuest();
        if (stop is "character" or "fame") {
            test.FailSave = context => stop == "character"
                ? context.ChangeTracker.Entries<Maple2.Database.Model.Character>().Any(entry => entry.State == EntityState.Modified && entry.Entity.Job == Job.Knight)
                : context.ChangeTracker.Entries<Maple2.Database.Model.CharacterUnlock>().Any(entry => entry.State == EntityState.Modified);
        }
        if (stop == "mark") {
            faults.Statement = "store-mark";
        }
        if (stop == "commit") {
            DatabaseRequest<Ms2Context>.CommitFault = after => {
                if (!after) {
                    DatabaseRequest<Ms2Context>.CommitFault = null;
                    throw new InvalidOperationException("the commit failed");
                }
            };
        }

        Assert.That(session.Quest.Complete(quest), Is.False);
        test.FailSave = null;
        faults.Statement = null;
        Assert.That((Stored(), InMemory()), Is.EqualTo((Open, Open)));

        Assert.That(session.Quest.Complete(quest), Is.True);
        Assert.That((Stored(), InMemory()), Is.EqualTo((Paid, Paid)));
    }

    // The commit is kept and its answer lost: the mark tells, and all of it is given once.
    [Test]
    public void ACommitWhoseAnswerIsLost_GivesItOnce() {
        Login(Awakening());
        HoldQuest();
        DatabaseRequest<Ms2Context>.CommitFault = after => {
            if (after) {
                DatabaseRequest<Ms2Context>.CommitFault = null;
                throw new InvalidOperationException("the commit's answer was lost");
            }
        };

        Assert.That(session.Quest.Complete(quest), Is.True);

        Assert.That((Stored(), InMemory()), Is.EqualTo((Paid, Paid)));
        Assert.That(session.Quest.Complete(quest), Is.False, "completed again");
        Assert.That(Stored(), Is.EqualTo(Paid));
    }

    // Prints what the exp, fame and job add to a completion's store (the character's and the unlock's rows), 50 each.
    [Test, Explicit("a measurement")]
    public void TheCostOfTheProgress() {
        Login(Awakening());
        HoldQuest();
        double Time(Func<GameStorage.Request, bool> also) {
            session.TrySavePurchase(also);
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < 50; i++) {
                Assert.That(session.TrySavePurchase(also), Is.True);
            }
            return watch.Elapsed.TotalMilliseconds / 50;
        }
        double without = Time(_ => true);
        double with = Time(db => db.SaveProgress(session.Player, new ProgressGain(Exp: 1, Alliance: Alliance, Fame: 1)));
        Console.WriteLine($"OUT: a store without progress {without:F1} ms, with it {with:F1} ms");
    }
}
