using System;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Server.Tests.Game.PacketHandlers;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// The market's searches on MySQL, whose sorting, text search and page cut are its own and not the in-memory provider's.
// Runs only when MS2_TEST_GAME_DB holds the connection string of a scratch MySQL game database.
public class MeretMarketSearchMySqlTests : MeretMarketSearchTests {
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");

    protected override DbContextOptions Options() {
        if (Connection == null) {
            Assert.Ignore("the order of a market page on MySQL needs a real database: set MS2_TEST_GAME_DB");
        }
        return new DbContextOptionsBuilder().UseMySql(Connection, ServerVersion.AutoDetect(Connection)).Options;
    }

    // The column takes no NULL, but it can hold the json null.
    protected override void RemoveLook(Ms2Context context, long id) {
        Assert.That(context.Database.ExecuteSqlInterpolated($"UPDATE `ugc-market-item` SET `Look` = 'null' WHERE `Id` = {id}"), Is.EqualTo(1));
    }

    [TearDown]
    public void TearDown() {
        if (Connection == null) {
            return;
        }
        using var context = new Ms2Context(Options());
        // Item 1: the listing whose item is gone.
        context.UgcMarketItem.Where(row => row.CharacterName == "Seller" && (row.ItemId == 1 || row.ItemId >= FirstItem && row.ItemId < FirstItem + Kinds)).ExecuteDelete();
    }
}
