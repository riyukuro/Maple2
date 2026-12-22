using System;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Game;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maple2.Server.Tests.Database;

// The row locks of the marriage and wedding hall rows, which the in-memory store does not have. Runs only when
// MS2_TEST_GAME_DB holds the connection string of a scratch MySQL game database.
public class MarriageMySqlTests {
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");

    private DbContextOptions options = null!;
    private GameStorage storage = null!;
    private long[] partners = null!;
    private Marriage[] marriages = null!;

    [SetUp]
    public void SetUp() {
        if (Connection == null) {
            Assert.Ignore("row locks need a real database: set MS2_TEST_GAME_DB");
        }
        options = new DbContextOptionsBuilder().UseMySql(Connection, ServerVersion.AutoDetect(Connection)).Options;
        using (var context = new Ms2Context(options)) {
            context.Database.EnsureCreated();
        }
        storage = new GameStorage(options, null!, null!, null!, null!, null!, null!, NullLogger<GameStorage>.Instance, null!);
        using GameStorage.Request db = storage.Context();
        partners = Enumerable.Range(0, 4).Select(_ => Create(db)).ToArray();
        marriages = new[] { db.CreateMarriage(partners[0], partners[1])!, db.CreateMarriage(partners[2], partners[3])! };
        foreach (Marriage marriage in marriages) {
            Assert.That(db.SetMarried(marriage.Id, DateTime.Now), Is.True);
        }
    }

    [TearDown]
    public void TearDown() {
        if (Connection == null || marriages == null) {
            return;
        }
        using var context = new Ms2Context(options);
        long[] ids = marriages.Select(marriage => marriage.Id).ToArray();
        context.WeddingHall.Where(row => ids.Contains(row.MarriageId)).ExecuteDelete();
        context.Marriage.Where(row => ids.Contains(row.Id)).ExecuteDelete();
    }

    private static long Create(GameStorage.Request db) {
        string name = "mm" + Guid.NewGuid().ToString("N")[..9];
        Account account = db.CreateAccount(new Account { Username = name }, "pw");
        var character = new Character { AccountId = account.Id, Name = name, Mastery = new Mastery() };
        character.ReturnMaps.Push(2000062);
        return db.CreateCharacter(character)!.Id;
    }

    // A charm is used inside the purchase's transaction, whose first read fixes what its plain reads see. The
    // partner's entry committed after that read is kept.
    [Test]
    public void ExpInAnOpenTransaction_KeepsThePartnersEntry() {
        using (GameStorage.Request db = storage.Context()) {
            db.BeginTransaction();
            Assert.That(db.IsMarried(partners[0]), Is.True); // the transaction's first read
            using (GameStorage.Request other = storage.Context()) {
                Assert.That(other.AddWeddingMissionExp(marriages[0].Id, partners[1], 7, DateTime.Now), Is.True);
            }
            Assert.That(db.AddWeddingMissionExp(marriages[0].Id, partners[0], 5, DateTime.Now), Is.True);
            Assert.That(db.Commit(), Is.True);
        }

        using GameStorage.Request after = storage.Context();
        Assert.That(after.GetMarriage(partners[0])!.ExpHistory.Select(exp => exp.Amount), Is.EqualTo(new[] { 7L, 5L }));
    }

    private static WeddingHall Hall(Marriage marriage, long time) => new() {
        Id = 0,
        MarriageId = marriage.Id,
        PackageId = 1,
        PackageHallId = 1,
        CeremonyTime = time,
        ReserverAccountId = 1,
        ReserverCharacterId = marriage.Partner1.CharacterId,
        ReserverName = "",
        PartnerName = "",
    };

    // Two couples pay for one time: the second one's payment finds the first one's hall, though its transaction had
    // read the halls before that one was stored.
    [TestCase(false)]
    [TestCase(true)]
    public void AHallStoredMeanwhile_TakesTheTime(bool change) {
        // A time of this test's own: other rows of the database may hold a rounder one.
        long time = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 86400 + Random.Shared.Next(400000);
        using GameStorage.Request db = storage.Context();
        WeddingHall? old = change ? db.CreateWeddingHall(Hall(marriages[1], time + 1), marriages[1]) : null;
        db.BeginTransaction();
        Assert.That(db.WeddingHallTimeIsAvailable(time), Is.True); // the transaction's first read
        using (GameStorage.Request other = storage.Context()) {
            Assert.That(other.CreateWeddingHall(Hall(marriages[0], time), marriages[0]), Is.Not.Null);
        }

        WeddingHall? stored = change
            ? db.ChangeWeddingHall(old!.Id, Hall(marriages[1], time), marriages[1])
            : db.CreateWeddingHall(Hall(marriages[1], time), marriages[1]);
        Assert.That(stored, Is.Null);
        db.Rollback();
    }

    [Test]
    public void AHallChangedAtItsOwnTime_IsStored() {
        long time = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 86400 + Random.Shared.Next(400000);
        using GameStorage.Request db = storage.Context();
        WeddingHall held = db.CreateWeddingHall(Hall(marriages[0], time), marriages[0])!;
        Assert.That(db.ChangeWeddingHall(held.Id, Hall(marriages[0], time), marriages[0]), Is.Not.Null);
    }
}
