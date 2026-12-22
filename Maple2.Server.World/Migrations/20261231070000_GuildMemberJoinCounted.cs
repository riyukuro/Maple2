using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Maple2.Server.World.Migrations
{
    /// <inheritdoc />
    public partial class GuildMemberJoinCounted : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "JoinCounted",
                table: "guild-member",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            // The joins from before the column: counted when they were made, not again at the next login.
            migrationBuilder.Sql("UPDATE `guild-member` SET `JoinCounted` = 1;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "JoinCounted",
                table: "guild-member");
        }
    }
}
