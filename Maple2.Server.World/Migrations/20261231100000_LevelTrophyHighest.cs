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
            // above the highest level is lowered to it here, once, but never below the goal of the last grade earned: the
            // character that reached it can be deleted since, and a finished grade shows its goal as reached. The grades
            // and their rewards stay, and a count below the level is raised at the next login, which also gives the grades
            // it reaches. 21100051 is the account's trophy (goals 10, 15 .. 50), 21100054 (15, 25, 35, 45), 21100055
            // (20, 30, 40, 50) and 21100056 (50), all three GMS2, are a character's own.
            Lower("(SELECT `AccountId` AS `Id`, MAX(`Level`) AS `Level` FROM `character` GROUP BY `AccountId`)", 21100051, 5, 5, 9);
            Lower("`character`", 21100054, 5, 10, 4);
            Lower("`character`", 21100055, 10, 10, 4);
            Lower("`character`", 21100056, 0, 50, 1);

            // The goal of grade n is first + step * n.
            void Lower(string levels, int trophy, int first, int step, int grades) {
                string earned = $"LEAST(JSON_LENGTH(a.`Grades`), {grades})";
                string count = $"GREATEST(c.`Level`, IF({earned} > 0, {first} + {step} * {earned}, 0))";
                migrationBuilder.Sql($"UPDATE `achievement` a JOIN {levels} c ON c.`Id` = a.`OwnerId` SET a.`Counter` = {count} " +
                    $"WHERE a.`Id` = {trophy} AND a.`Counter` > {count};");
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The level ups counted before are not known any more; the counts stay.
        }
    }
}
