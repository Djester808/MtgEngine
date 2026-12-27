using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MtgEngine.Api.Migrations
{
    /// <inheritdoc />
    public partial class DeckFolders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DeckOrder",
                table: "Collections",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "FolderId",
                table: "Collections",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "DeckFolders",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 60, nullable: false),
                    NameKey = table.Column<string>(type: "TEXT", maxLength: 60, nullable: false),
                    Position = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeckFolders", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Collections_FolderId",
                table: "Collections",
                column: "FolderId");

            migrationBuilder.CreateIndex(
                name: "IX_DeckFolders_UserId_NameKey",
                table: "DeckFolders",
                columns: new[] { "UserId", "NameKey" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Collections_DeckFolders_FolderId",
                table: "Collections",
                column: "FolderId",
                principalTable: "DeckFolders",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Collections_DeckFolders_FolderId",
                table: "Collections");

            migrationBuilder.DropTable(
                name: "DeckFolders");

            migrationBuilder.DropIndex(
                name: "IX_Collections_FolderId",
                table: "Collections");

            migrationBuilder.DropColumn(
                name: "DeckOrder",
                table: "Collections");

            migrationBuilder.DropColumn(
                name: "FolderId",
                table: "Collections");
        }
    }
}
