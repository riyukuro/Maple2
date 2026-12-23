using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Maple2.Server.World.Migrations
{
    /// <inheritdoc />
    public partial class ChapterRewardRarity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The chapter book rewards were read with rarity and amount swapped: "20001144,1,15" gave 1 item of rarity
            // 15. These are the rewards of an amount above 1; nothing else in the data gives one of these items at that
            // rarity (all are of rarity 1). Such a row gets rarity 1 and its amount times the reward's. All 8 bind on
            // loot, so from rarity 4 the transfer flag was made as 8 (bind); at rarity 1 it is 14 (bind, trade, split).
            // MySQL sets the columns in this order, so the first two still read the old rarity.
            migrationBuilder.Sql(
                "UPDATE `item` SET "
                + "`Transfer` = IF(`Rarity` >= 4 AND JSON_EXTRACT(`Transfer`, '$.Flag') = 8, JSON_SET(`Transfer`, '$.Flag', 14), `Transfer`), "
                + "`Amount` = `Amount` * `Rarity`, "
                + "`Rarity` = 1 "
                + "WHERE (`ItemId`, `Rarity`) IN ((20001144, 15), (20001145, 15), (20301101, 10), (20301103, 5), "
                + "(20301978, 2), (20301979, 2), (20301980, 2), (20301981, 2));");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Nothing to undo: the rows are right items for every version.
        }
    }
}
