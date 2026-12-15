using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MtgEngine.Api.Migrations
{
    /// <inheritdoc />
    public partial class MergeFinishNotes : Migration
    {
        /// <inheritdoc />
        // A card keeps one note (#121). Each per-finish note is appended to the card's note as a line
        // under its finish's name, in finish order, and then every finish entry loses its Notes key.
        // A finish note is skipped only when its trimmed text equals the whole original card note or
        // the whole note of an earlier finish; an equal later finish adds its name to that earlier
        // line ("Nonfoil, Foil: x"). The one UPDATE reads only the original columns, so lines it adds
        // never feed back into the check. Nothing is truncated, so the merged note can pass the
        // 4,000-character limit of PUT …/cards; unreadable metadata is left alone.
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            static string Raw(string key) => $"json_extract(\"FinishMetadataJson\", '$.{key}.Notes')";
            static string Trimmed(string key) => $"trim(COALESCE({Raw(key)}, ''))";
            const string Card = "trim(COALESCE(\"Notes\", ''))";
            string n = Trimmed("nonfoil"), f = Trimmed("foil"), e = Trimmed("etched");
            var nonfoil = $"""
                CASE WHEN {n} <> '' AND {n} <> {Card}
                     THEN 'Nonfoil' || CASE WHEN {f} = {n} THEN ', Foil' ELSE '' END || CASE WHEN {e} = {n} THEN ', Etched' ELSE '' END || ': ' || {Raw("nonfoil")} END
                """;
            var foil = $"""
                CASE WHEN {f} <> '' AND {f} <> {Card} AND {f} <> {n}
                     THEN 'Foil' || CASE WHEN {e} = {f} THEN ', Etched' ELSE '' END || ': ' || {Raw("foil")} END
                """;
            var etched = $"""
                CASE WHEN {e} <> '' AND {e} <> {Card} AND {e} <> {n} AND {e} <> {f} THEN 'Etched: ' || {Raw("etched")} END
                """;
            migrationBuilder.Sql($"""
                UPDATE "CollectionCards"
                SET "Notes" = substr(COALESCE(char(10) || NULLIF("Notes", ''), '') || COALESCE(char(10) || ({nonfoil}), '')
                                     || COALESCE(char(10) || ({foil}), '') || COALESCE(char(10) || ({etched}), ''), 2)
                WHERE json_valid("FinishMetadataJson")
                  AND (({nonfoil}) IS NOT NULL OR ({foil}) IS NOT NULL OR ({etched}) IS NOT NULL);
                """);
            migrationBuilder.Sql("""
                UPDATE "CollectionCards"
                SET "FinishMetadataJson" = json_remove("FinishMetadataJson", '$.nonfoil.Notes', '$.foil.Notes', '$.etched.Notes')
                WHERE json_valid("FinishMetadataJson") AND "FinishMetadataJson" LIKE '%"Notes"%';
                """);
        }

        /// <inheritdoc />
        // A merged note cannot be split back into finishes. Rolling back keeps the card note in the
        // database, but the previous code falls back to it only for a finish with no stored entry, so a
        // finish that has stored details shows no note in the old metadata panel and full export.
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
