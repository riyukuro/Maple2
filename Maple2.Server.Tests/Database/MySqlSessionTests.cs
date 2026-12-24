using System;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// A session on a scratch MySQL game database (MS2_TEST_GAME_DB), with what the database has of it. For tests that stop
// a store at one of its writes or at its commit: a real rollback is needed.
public abstract class MySqlSessionTests {
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");

    protected TestGameSession test = null!;
    protected GameSession session => test.Session;
    private protected StoreFaults faults = null!;
    private IDisposable? held;

    // Not connected: the caller stores its items, then calls Start.
    protected void Login() {
        if (Connection == null) {
            Assert.Ignore("a store's rollback needs a real database: set MS2_TEST_GAME_DB");
        }
        faults = new StoreFaults();
        test = new TestGameSession(new DbContextOptionsBuilder().UseMySql(Connection, ServerVersion.AutoDetect(Connection))
            .AddInterceptors(faults.Interceptors).Options);
        held = GameStorage.HoldOwners(test.AccountId, test.CharacterId);
    }

    protected void Start() {
        test.Start().State = SessionState.Connected;
        SaveAll();
    }

    protected void SaveAll() {
        Assume.That(session.TrySavePurchase(db => session.Item.Inventory.SaveBeside(db, new System.Collections.Generic.HashSet<long>())
                                                  && db.SavePlayer(session.Player)), Is.True, "all is stored");
        test.TakeSent();
    }

    [TearDown]
    public void EndFaults() {
        DatabaseRequest<Ms2Context>.CommitFault = null;
        if (faults != null!) {
            faults.Statement = null;
            test.FailSave = null;
        }
        held?.Dispose();
        held = null;
    }

    // The next commit fails before (nothing stored) or after it (stored, the answer lost); once.
    protected static void FailCommit(bool stored) => DatabaseRequest<Ms2Context>.CommitFault = after => {
        if (after == stored) {
            DatabaseRequest<Ms2Context>.CommitFault = null;
            throw new InvalidOperationException("the test stopped this commit");
        }
    };

    protected (long Owner, int Amount) Row(long uid) {
        using var context = new Ms2Context(test.Options);
        return context.Item.AsNoTracking().Where(row => row.Id == uid).AsEnumerable().Select(row => (row.OwnerId, row.Amount)).FirstOrDefault();
    }

    // What a login now would find of the item in the bag.
    protected int StoredCount(int itemId) => StoredCount(itemId, test.CharacterId);

    protected int StoredCount(int itemId, long owner) {
        using var context = new Ms2Context(test.Options);
        return context.Item.AsNoTracking().Where(row => row.OwnerId == owner && row.ItemId == itemId).Sum(row => row.Amount);
    }

    protected int BagCount(int itemId) => session.Item.Inventory.Filter(item => item.Id == itemId).Sum(item => item.Amount);

    protected static ItemMetadata Stack(int id, int slotMax = 100) => TestGameSession.Metadata(id, type: 2, slotMax: slotMax);
}
