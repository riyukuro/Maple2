using System;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Maple2.Server.World.Migrations
{
    /// <inheritdoc />
    public partial class AddUgdPublish : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ugd-published",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    AccountId = table.Column<long>(type: "bigint", nullable: false),
                    ProjectId = table.Column<long>(type: "bigint", nullable: false),
                    AuthorName = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Name = table.Column<string>(type: "varchar(30)", maxLength: 30, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Description = table.Column<string>(type: "varchar(200)", maxLength: 200, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Script = table.Column<string>(type: "text", nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Cubes = table.Column<byte[]>(type: "blob", nullable: false),
                    CubeCount = table.Column<int>(type: "int", nullable: false),
                    ScriptBytes = table.Column<int>(type: "int", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false),
                    RatingCount = table.Column<int>(type: "int", nullable: false),
                    RatingSum = table.Column<int>(type: "int", nullable: false),
                    Clears = table.Column<int>(type: "int", nullable: false),
                    Hidden = table.Column<bool>(type: "tinyint(1)", nullable: false),
                    Withdrawn = table.Column<bool>(type: "tinyint(1)", nullable: false),
                    PublishTime = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    CreationTime = table.Column<DateTime>(type: "datetime(6)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ugd-published", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ugd-published_account_AccountId",
                        column: x => x.AccountId,
                        principalTable: "account",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "ugd-rating",
                columns: table => new
                {
                    PublishedId = table.Column<long>(type: "bigint", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false),
                    CharacterId = table.Column<long>(type: "bigint", nullable: false),
                    AccountId = table.Column<long>(type: "bigint", nullable: false),
                    Score = table.Column<byte>(type: "tinyint unsigned", nullable: false),
                    ClearTime = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    RateTime = table.Column<DateTime>(type: "datetime(6)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ugd-rating", x => new { x.PublishedId, x.Version, x.CharacterId });
                    table.ForeignKey(
                        name: "FK_ugd-rating_character_CharacterId",
                        column: x => x.CharacterId,
                        principalTable: "character",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ugd-rating_ugd-published_PublishedId",
                        column: x => x.PublishedId,
                        principalTable: "ugd-published",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "ugd-report",
                columns: table => new
                {
                    PublishedId = table.Column<long>(type: "bigint", nullable: false),
                    AccountId = table.Column<long>(type: "bigint", nullable: false),
                    CharacterId = table.Column<long>(type: "bigint", nullable: false),
                    Reason = table.Column<byte>(type: "tinyint unsigned", nullable: false),
                    Reviewed = table.Column<bool>(type: "tinyint(1)", nullable: false),
                    Time = table.Column<DateTime>(type: "datetime(6)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ugd-report", x => new { x.PublishedId, x.AccountId });
                    table.ForeignKey(
                        name: "FK_ugd-report_account_AccountId",
                        column: x => x.AccountId,
                        principalTable: "account",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ugd-report_ugd-published_PublishedId",
                        column: x => x.PublishedId,
                        principalTable: "ugd-published",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_ugd-published_AccountId_ProjectId",
                table: "ugd-published",
                columns: new[] { "AccountId", "ProjectId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ugd-published_PublishTime",
                table: "ugd-published",
                column: "PublishTime");

            migrationBuilder.CreateIndex(
                name: "IX_ugd-rating_CharacterId",
                table: "ugd-rating",
                column: "CharacterId");

            migrationBuilder.CreateIndex(
                name: "IX_ugd-report_AccountId",
                table: "ugd-report",
                column: "AccountId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ugd-rating");

            migrationBuilder.DropTable(
                name: "ugd-report");

            migrationBuilder.DropTable(
                name: "ugd-published");
        }
    }
}
