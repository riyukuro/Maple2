using System;
using Maple2.Database.Storage;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// The upload token on MySQL, where it is written with one statement that the in-memory store does not run. Runs only
// when MS2_TEST_GAME_DB holds the connection string of a scratch MySQL game database.
public class UploadTokenMySqlTests {
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");

    [Test]
    public void ANewLogin_ReplacesTheToken() {
        if (Connection == null) {
            Assert.Ignore("the token's statement needs a real database: set MS2_TEST_GAME_DB");
        }
        var test = new TestGameSession(new DbContextOptionsBuilder().UseMySql(Connection, ServerVersion.AutoDetect(Connection)).Options);
        using GameStorage.Request db = test.Storage.Context();

        string first = db.NewUploadToken(test.AccountId);
        Assert.That(db.IsUploadToken(test.AccountId, first), Is.True);
        string second = db.NewUploadToken(test.AccountId);

        Assert.Multiple(() => {
            Assert.That(db.IsUploadToken(test.AccountId, second), Is.True);
            Assert.That(db.IsUploadToken(test.AccountId, first), Is.False);
        });
    }
}
