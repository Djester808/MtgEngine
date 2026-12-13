using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MtgEngine.Api.Migrations
{
    /// <inheritdoc />
    public partial class LifeSeatTokens : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ClientMatchId",
                table: "LifeMatches",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "LifeSeatTokens",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    UserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    RevokedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LifeSeatTokens", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LifeSeatTokens_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_LifeMatches_ClientMatchId",
                table: "LifeMatches",
                column: "ClientMatchId",
                unique: true,
                filter: "\"ClientMatchId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_LifeSeatTokens_ExpiresAt",
                table: "LifeSeatTokens",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_LifeSeatTokens_UserId",
                table: "LifeSeatTokens",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LifeSeatTokens");

            migrationBuilder.DropIndex(
                name: "IX_LifeMatches_ClientMatchId",
                table: "LifeMatches");

            migrationBuilder.DropColumn(
                name: "ClientMatchId",
                table: "LifeMatches");
        }
    }
}
