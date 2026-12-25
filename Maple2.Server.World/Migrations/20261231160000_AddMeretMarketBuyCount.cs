using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Maple2.Server.World.Migrations
{
    /// <inheritdoc />
    public partial class AddMeretMarketBuyCount : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "meret-market-buy-count",
                columns: table => new
                {
                    Owner = table.Column<byte>(type: "tinyint unsigned", nullable: false),
                    OwnerId = table.Column<long>(type: "bigint", nullable: false),
                    MarketId = table.Column<int>(type: "int", nullable: false),
                    Count = table.Column<int>(type: "int", nullable: false),
                    LastBuy = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_meret-market-buy-count", x => new { x.Owner, x.OwnerId, x.MarketId });
                })
                .Annotation("MySql:CharSet", "utf8mb4");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "meret-market-buy-count");
        }
    }
}
