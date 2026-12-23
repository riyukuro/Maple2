using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Maple2.Server.World.Migrations
{
    /// <inheritdoc />
    public partial class LevelTrophyHighest : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The level trophies counted the level ups of every character; they hold the highest level reached. A count
            // above the highest level is lowered to it here, once. The grades and their rewards stay, and a count below
            // the level is raised at the next login, which also gives the grades it reaches. 21100051 is the account's
            // trophy, 21100054 to 21100056 (GMS2) are a character's own.
            migrationBuilder.Sql(
                "UPDATE `achievement` a JOIN (SELECT `AccountId`, MAX(`Level`) AS `Highest` FROM `character` GROUP BY `AccountId`) c " +
                "ON c.`AccountId` = a.`OwnerId` SET a.`Counter` = c.`Highest` WHERE a.`Id` = 21100051 AND a.`Counter` > c.`Highest`;");
            migrationBuilder.Sql(
                "UPDATE `achievement` a JOIN `character` c ON c.`Id` = a.`OwnerId` SET a.`Counter` = c.`Level` " +
                "WHERE a.`Id` IN (21100054, 21100055, 21100056) AND a.`Counter` > c.`Level`;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The level ups counted before are not known any more; the counts stay.
        }
    }
}
