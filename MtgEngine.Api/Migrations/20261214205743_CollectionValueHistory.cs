using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MtgEngine.Api.Migrations
{
    /// <inheritdoc />
    public partial class CollectionValueHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CollectionValueSnapshots",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    CollectionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CapturedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ValueUsd = table.Column<decimal>(type: "TEXT", nullable: false),
                    PricedCopies = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CollectionValueSnapshots", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CollectionValueSnapshots_Collections_CollectionId",
                        column: x => x.CollectionId,
                        principalTable: "Collections",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CollectionValueSnapshots_CapturedAt",
                table: "CollectionValueSnapshots",
                column: "CapturedAt");

            migrationBuilder.CreateIndex(
                name: "IX_CollectionValueSnapshots_CollectionId_CapturedAt",
                table: "CollectionValueSnapshots",
                columns: new[] { "CollectionId", "CapturedAt" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CollectionValueSnapshots");
        }
    }
}
