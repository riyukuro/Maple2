using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Game.Dungeon;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Maple2.Server.Tests.Database;

// A character keeps a row for every dungeon room, and each save (every logout) brings all of them: only the rows that
// differ from the stored ones are written. MySQL reads the stored ones with its own statement, so the tests run there
// too when MS2_TEST_GAME_DB names a scratch game database.
[TestFixture(false)]
[TestFixture(true)]
public class DungeonRecordSaveTests(bool mySql) {
    private const int FirstRoom = 29006001;
    private const int Rooms = 50;
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");

    private readonly Writes writes = new();
    private TestGameSession test = null!;
    private DungeonRecord[] records = null!;
    private HashSet<int> accountRooms = null!;

    [SetUp]
    public void SetUp() {
        var builder = new DbContextOptionsBuilder();
        if (mySql) {
            if (Connection == null) {
                Assert.Ignore("the locked read is MySQL SQL: set MS2_TEST_GAME_DB");
            }
            builder.UseMySql(Connection, ServerVersion.AutoDetect(Connection));
        } else {
            builder.UseInMemoryDatabase(Guid.NewGuid().ToString())
                .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning));
        }
        test = new TestGameSession(builder.AddInterceptors(writes).Options);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        records = Enumerable.Range(FirstRoom, Rooms)
            .Select(room => new DungeonRecord(room) { TotalClears = room - FirstRoom, ClearTimestamp = now, UnionCooldownTimestamp = now + 86400 }).ToArray();
        accountRooms = [FirstRoom, FirstRoom + 1];
        using GameStorage.Request db = test.Storage.Context();
        foreach (DungeonRecord record in records) {
            Assert.That(db.CreateDungeonRecord(record, test.CharacterId), Is.Not.Null);
            if (accountRooms.Contains(record.DungeonId)) {
                Assert.That(db.CreateDungeonAccountRecord(test.AccountId, record), Is.True);
            }
        }
    }

    private bool Save() {
        writes.Clear();
        using GameStorage.Request db = test.Storage.Context();
        db.BeginTransaction();
        return db.SaveDungeonRecords(test.AccountId, test.CharacterId, accountRooms, records) && db.Commit();
    }

    private Dictionary<int, DungeonRecord> Stored() {
        using GameStorage.Request db = test.Storage.Context();
        return db.GetDungeonRecords(test.CharacterId);
    }

    [Test]
    public void NothingChanged_WritesNoRow() {
        Assert.That(Save(), Is.True);
        Assert.That(writes.Rows, Is.Empty);
    }

    [Test]
    public void OnlyChangedRoomsAreWritten() {
        records[1].UnionClears = 3; // an account room: its account row too
        records[7].TotalClears = 90;
        records[9].CooldownTimestamp = records[9].ClearTimestamp + 60;

        Assert.That(Save(), Is.True);
        Assert.That(writes.Rows, Is.EquivalentTo(new[] {
            ("DungeonRecord", FirstRoom + 1), ("DungeonAccountRecord", FirstRoom + 1), ("DungeonRecord", FirstRoom + 7), ("DungeonRecord", FirstRoom + 9),
        }));
        Dictionary<int, DungeonRecord> stored = Stored();
        Assert.Multiple(() => {
            Assert.That(stored[FirstRoom + 1].UnionClears, Is.EqualTo(3));
            Assert.That(stored[FirstRoom + 7].TotalClears, Is.EqualTo(90));
            Assert.That(stored[FirstRoom + 9].CooldownTimestamp, Is.EqualTo(records[9].CooldownTimestamp));
            Assert.That(stored[FirstRoom + 8].TotalClears, Is.EqualTo(8));
        });
        Assert.That(Save(), Is.True);
        Assert.That(writes.Rows, Is.Empty, "the second save has nothing left to write");
    }

    // The comparison is with the database, not with what the character last stored: a row changed there by somebody
    // else (a reset) gets the character's values again, as when all rows were written.
    [Test]
    public void ARowChangedInTheDatabase_IsWrittenAgain() {
        using (var context = new Ms2Context(test.Options)) {
            Maple2.Database.Model.DungeonRecord row = context.DungeonRecord.AsTracking().Single(row => row.OwnerId == test.CharacterId && row.DungeonId == FirstRoom + 4);
            row.LifetimeRecord = 77;
            context.SaveChanges();
        }

        Assert.That(Save(), Is.True);
        Assert.That(writes.Rows, Is.EqualTo(new[] { ("DungeonRecord", FirstRoom + 4) }));
        Assert.That(Stored()[FirstRoom + 4].LifetimeRecord, Is.EqualTo(-1));
    }

    private sealed class Writes : SaveChangesInterceptor {
        public readonly List<(string Table, int Room)> Rows = [];

        public void Clear() => Rows.Clear();

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) {
            Rows.AddRange(eventData.Context!.ChangeTracker.Entries().Where(entry => entry.State == EntityState.Modified)
                .Where(entry => entry.Metadata.FindProperty("DungeonId") != null)
                .Select(entry => (entry.Metadata.ClrType.Name, (int) entry.Property("DungeonId").CurrentValue!)));
            return result;
        }
    }
}
