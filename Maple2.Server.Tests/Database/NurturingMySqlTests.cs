using System;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maple2.Server.Tests.Database;

// A feeding stored in a transaction that read before a visitor's play on another channel committed, on MySQL: the
// transaction's reads see its snapshot (REPEATABLE READ), which the in-memory store cannot show. Runs only when
// MS2_TEST_GAME_DB holds the connection string of a scratch MySQL game database.
public class NurturingMySqlTests {
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");
    private const int Pet = 50300901;

    private static readonly FunctionCubeMetadata.NurturingData Data = new(default, default,
        [new FunctionCubeMetadata.NurturingData.Growth(100, 1, default), new FunctionCubeMetadata.NurturingData.Growth(200, 2, default)], "tag");

    private DbContextOptions options = null!;
    private GameStorage storage = null!;
    private long owner;
    private long visitor;

    [SetUp]
    public void SetUp() {
        if (Connection == null) {
            Assert.Ignore("the transaction snapshot needs a real database: set MS2_TEST_GAME_DB");
        }
        options = new DbContextOptionsBuilder().UseMySql(Connection, ServerVersion.AutoDetect(Connection)).Options;
        storage = new GameStorage(options, null!, null!, null!, null!, null!, null!, NullLogger<GameStorage>.Instance, null!);
        // Ids no account has: the rows are found, and removed, by them.
        owner = 7_200_000_000_000 + Random.Shared.NextInt64(1_000_000_000) * 10;
        visitor = owner + 1;
    }

    [TearDown]
    public void TearDown() {
        if (Connection == null) {
            return;
        }
        using var context = new Ms2Context(options);
        context.NurturingDaily.Where(row => row.OwnerId == owner).ExecuteDelete();
        context.Nurturing.Where(row => row.AccountId == owner).ExecuteDelete();
    }

    private static InteractCube Cube() {
        return new InteractCube(new Vector3B(1, 2, 3), new FunctionCubeMetadata(Pet, 0, default, default, InteractCubeControlType.Nurturing, [], 0, Data));
    }

    // The owner's feeding runs in a transaction that read the pet (and, in play, the wallet and the feed) first; a
    // visitor's play commits after that read and before the feeding's store. The stored pet has both. Before, the
    // feeding locked the row and then read it with a plain read, the transaction's snapshot from before the play,
    // and wrote the play away.
    [Test]
    public void Feeding_AfterAPlayCommittedSinceItsFirstRead_KeepsThePlay() {
        InteractCube cube = Cube();
        using (GameStorage.Request create = storage.Context()) {
            Assert.That(create.CreateNurturing(owner, Data, Pet), Is.Not.Null);
        }

        using GameStorage.Request feeding = storage.Context();
        feeding.BeginTransaction();
        Assert.That(feeding.GetNurturing(owner, Pet, Data), Is.Not.Null); // the snapshot is taken here

        long played;
        using (GameStorage.Request play = storage.Context()) {
            Nurturing? afterPlay = play.RecordNurturing(visitor, owner, cube, played: true, stored => stored.Play(visitor, 10, 3));
            Assert.That(afterPlay, Is.Not.Null);
            played = afterPlay!.Exp;
        }

        Nurturing? fed = feeding.RecordNurturing(owner, owner, cube, played: false, stored => {
            stored.Feed(10);
            return true;
        });
        Assert.That(fed, Is.Not.Null);
        Assert.That(feeding.Commit(), Is.True);

        using var context = new Ms2Context(options);
        Maple2.Database.Model.Nurturing row = context.Nurturing.AsNoTracking().Single(row => row.AccountId == owner && row.InteractId == Pet);
        Assert.Multiple(() => {
            Assert.That(row.PlayedBy, Does.Contain(visitor));
            Assert.That(row.Exp, Is.GreaterThan(played));
            Assert.That(fed!.PlayedBy, Does.Contain(visitor));
        });
    }
}
