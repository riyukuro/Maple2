using System;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Database;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// DungeonClearMailTests again on MySQL, where a store is one transaction, and the clear's store stopped at each of its
// points: the count is taken with the item, or neither is. Runs only when MS2_TEST_GAME_DB holds the connection string
// of a scratch MySQL game database.
public class DungeonClearItemMySqlTests : DungeonClearMailTests {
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

    private (int Clears, int Items) Stored() {
        using GameStorage.Request db = test.Storage.Context();
        int clears = db.GetDungeonRecords(test.CharacterId).Values.Sum(record => record.TotalClears);
        using var context = new Ms2Context(test.Options);
        return (clears, context.Item.Where(row => row.OwnerId == test.CharacterId && row.ItemId == RewardItem).Sum(row => row.Amount) + Mailed());
    }

    [Test]
    public void AStoppedClear_StoresCountAndItemOrNeither([Values] bool fullBag, [Values("item", "record", "mark", "commit", "answer")] string stop) {
        GameSession session = Start(fullBag);
        (int clears, int items) = Stored();
        switch (stop) {
            case "item":
                test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Item>().Any(entry => entry.State == EntityState.Added);
                break;
            case "record":
                test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.DungeonRecord>().Any(entry => entry.State != EntityState.Unchanged);
                break;
            case "mark":
                faults.Statement = "store-mark";
                break;
            default:
                DatabaseRequest<Ms2Context>.CommitFault = after => {
                    if (after == (stop == "answer")) {
                        DatabaseRequest<Ms2Context>.CommitFault = null;
                        throw new InvalidOperationException("the test stopped this commit");
                    }
                };
                break;
        }

        room.ChangeState(DungeonState.Clear);
        test.FailSave = null;
        faults.Statement = null;

        int given = stop == "answer" ? 1 : 0;
        Assert.That(Stored(), Is.EqualTo((clears + given, items + given)));
        session.SessionSave();
        Assert.That(Stored(), Is.EqualTo((clears + given, items + given)), "after the next save");
    }
}
