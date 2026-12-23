using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Model.Enum;
using Maple2.Server.Core.Modules;
using Maple2.Server.World.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using DbBinding = Maple2.Database.Model.ItemBinding;
using DbItem = Maple2.Database.Model.Item;
using DbTransfer = Maple2.Database.Model.ItemTransfer;

namespace Maple2.Server.Tests.Database;

// The chapter book rewards that were stored with rarity and amount swapped: the migration ChapterRewardRarity gives
// exactly those rows rarity 1 and the reward's amount, and leaves every other row. It is one statement, run here in a
// transaction that is rolled back; it needs MS2_TEST_GAME_DB.
public class ChapterRewardRarityMigrationTests {
    private const TransferFlag AtRarityOne = TransferFlag.Bind | TransferFlag.Trade | TransferFlag.Split;

    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");

    private static string Statement() => new ChapterRewardRarity().UpOperations.OfType<SqlOperation>().Single().Sql;

    private static DbItem Row(int itemId, int rarity, int amount, TransferFlag? flag, DbBinding? binding = null) => new() {
        OwnerId = -1472,
        ItemId = itemId,
        Rarity = rarity,
        Amount = amount,
        Appearance = new Maple2.Database.Model.ColorAppearance(default),
        Transfer = flag == null ? null : new DbTransfer(flag.Value, 0, 3, binding),
    };

    [Test]
    public void SwappedRows_GetRarityOneAndTheAmount_OthersStay() {
        if (Connection == null) {
            Assert.Ignore("the statement is MySQL's: set MS2_TEST_GAME_DB");
        }
        var owner = new DbBinding(7, "Owner");
        (DbItem Row, int Rarity, int Amount, TransferFlag? Flag)[] cases = [
            (Row(20001144, 15, 1, TransferFlag.Bind, owner), 1, 15, AtRarityOne),
            (Row(20001145, 15, 2, TransferFlag.Bind), 1, 30, AtRarityOne),
            (Row(20301101, 10, 1, TransferFlag.Bind), 1, 10, AtRarityOne),
            (Row(20301103, 5, 3, TransferFlag.Bind), 1, 15, AtRarityOne),
            (Row(20301978, 2, 1, AtRarityOne), 1, 2, AtRarityOne),
            (Row(20301979, 2, 1, AtRarityOne), 1, 2, AtRarityOne),
            (Row(20301980, 2, 1, AtRarityOne), 1, 2, AtRarityOne),
            (Row(20301981, 2, 4, AtRarityOne), 1, 8, AtRarityOne),
            // A flag changed since, and a row without a transfer block, keep theirs.
            (Row(20001144, 15, 1, TransferFlag.None), 1, 15, TransferFlag.None),
            (Row(20001144, 15, 1, null), 1, 15, null),
            // Right copies, another rarity of the same items, and other items at those rarities.
            (Row(20001144, 1, 15, AtRarityOne, owner), 1, 15, AtRarityOne),
            (Row(20001144, 10, 1, TransferFlag.Bind), 10, 1, TransferFlag.Bind),
            (Row(20301101, 5, 1, TransferFlag.Bind), 5, 1, TransferFlag.Bind),
            (Row(20301978, 5, 1, TransferFlag.Bind), 5, 1, TransferFlag.Bind),
            (Row(20301102, 5, 1, TransferFlag.Bind), 5, 1, TransferFlag.Bind),
        ];

        using var context = new Ms2Context(GameDbModule.Options(Connection!));
        // The statement reads every row: two runs at once on one database would each wait for the other's rows.
        context.Database.OpenConnection();
        context.Database.ExecuteSqlRaw("DO GET_LOCK('ChapterRewardRarityMigrationTests', 60)");
        using var transaction = context.Database.BeginTransaction();
        context.AddRange(cases.Select(row => row.Row));
        context.SaveChanges();
        long[] ids = cases.Select(row => row.Row.Id).ToArray();

        // The second run finds nothing left to change.
        for (int run = 0; run < 2; run++) {
            context.Database.ExecuteSqlRaw(Statement());
            Dictionary<long, DbItem> stored = context.Set<DbItem>().AsNoTracking().Where(item => ids.Contains(item.Id)).ToDictionary(item => item.Id);
            Assert.Multiple(() => {
                foreach ((DbItem row, int rarity, int amount, TransferFlag? flag) in cases) {
                    DbItem now = stored[row.Id];
                    string what = $"{row.ItemId}, rarity {row.Rarity}";
                    Assert.That((now.Rarity, now.Amount, now.Transfer?.Flag), Is.EqualTo((rarity, amount, flag)), what);
                    Assert.That(now.Transfer?.Binding, Is.EqualTo(row.Transfer?.Binding), what);
                    Assert.That(now.Transfer?.RepackageCount, Is.EqualTo(row.Transfer?.RepackageCount), what);
                }
            });
        }
    }
}
