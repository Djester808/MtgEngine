using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MtgEngine.Api.Migrations
{
    /// <inheritdoc />
    public partial class MergeFinishNotes : Migration
    {
        /// <inheritdoc />
        // A card keeps one note (#121). Each per-finish note that is not already part of the card's
        // note is appended to it under its finish's name, in finish order, and then every finish entry
        // loses its Notes key. Nothing is truncated; unreadable metadata is left alone.
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var (key, label) in new[] { ("nonfoil", "Nonfoil"), ("foil", "Foil"), ("etched", "Etched") })
            {
                var note = $"json_extract(\"FinishMetadataJson\", '$.{key}.Notes')";
                migrationBuilder.Sql($"""
                    UPDATE "CollectionCards"
                    SET "Notes" = CASE WHEN "Notes" IS NULL OR "Notes" = '' THEN '{label}: ' || {note}
                                       ELSE "Notes" || char(10) || '{label}: ' || {note} END
                    WHERE json_valid("FinishMetadataJson")
                      AND trim(COALESCE({note}, '')) <> ''
                      AND instr(COALESCE("Notes", ''), {note}) = 0;
                    """);
            }
            migrationBuilder.Sql("""
                UPDATE "CollectionCards"
                SET "FinishMetadataJson" = json_remove("FinishMetadataJson", '$.nonfoil.Notes', '$.foil.Notes', '$.etched.Notes')
                WHERE json_valid("FinishMetadataJson") AND "FinishMetadataJson" LIKE '%"Notes"%';
                """);
        }

        /// <inheritdoc />
        // A merged note cannot be split back into finishes; rolling back keeps the one note, which the
        // previous code reads as every finish's fallback note.
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
