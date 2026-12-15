using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MtgEngine.Api.Migrations
{
    /// <inheritdoc />
    // A card's language is one of Scryfall's codes (#121). Every stored value is mapped through a
    // snapshot of the import's alias table (jp → ja, zh_CN → zhs, Japanese → ja …), ignoring case
    // and outer spaces. A value the table does not know becomes en, and the old value is appended to
    // the row note ("Language before cleanup: xx") so nothing is lost. Rows that then share a unique
    // key (collection, printing or unpinned card, board, language) are merged before the language is
    // written, so the unique indexes never see a duplicate: the surviving row is the one already
    // stored under the code, else the earliest added, else the lowest id. Quantities are summed,
    // notes are joined in that order (a blank note, or one that is already the whole note or one
    // whole line of it, adds nothing), tags are unioned (case-insensitive, sorted, the earlier row's
    // spelling kept, no 20-tag cap), and finish metadata is json_patched so the surviving row wins
    // field by field. Unreadable finish metadata is left out of the patch rather than failing.
    public partial class CanonicalCardLanguages : Migration
    {
        /// <summary>The import's language table as it stood when this migration was written. A
        /// migration never reads live code: a later edit to the table must not change what it did.</summary>
        internal static readonly (string Alias, string Code)[] Aliases =
        [
            ("en", "en"), ("english", "en"),
            ("ja", "ja"), ("jp", "ja"), ("japanese", "ja"),
            ("de", "de"), ("german", "de"),
            ("fr", "fr"), ("french", "fr"),
            ("it", "it"), ("italian", "it"),
            ("es", "es"), ("spanish", "es"),
            ("pt", "pt"), ("portuguese", "pt"), ("portuguese (brazil)", "pt"),
            ("ko", "ko"), ("kr", "ko"), ("korean", "ko"),
            ("ru", "ru"), ("russian", "ru"),
            ("zhs", "zhs"), ("zh_cn", "zhs"), ("cs", "zhs"), ("simplified chinese", "zhs"), ("chinese simplified", "zhs"), ("chinese", "zhs"),
            ("zht", "zht"), ("zh_tw", "zht"), ("ct", "zht"), ("traditional chinese", "zht"), ("chinese traditional", "zht"),
            ("he", "he"), ("hebrew", "he"),
            ("la", "la"), ("latin", "la"),
            ("grc", "grc"), ("ancient greek", "grc"),
            ("ar", "ar"), ("arabic", "ar"),
            ("sa", "sa"), ("sanskrit", "sa"),
            ("ph", "ph"), ("phyrexian", "ph"),
            ("qya", "qya"), ("quenya", "qya"),
            ("dw", "dw"), ("dwarvish", "dw"),
            ("tlh", "tlh"), ("klingon", "tlh"),
        ];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            var values = string.Join(", ", Aliases.Select(a => $"('{a.Alias}', '{a.Code}')"));
            const string Group = "(SELECT r0.\"GroupKey\" FROM \"__LanguageRows\" r0 WHERE r0.\"Id\" = \"CollectionCards\".\"Id\")";
            const string Members = "\"__LanguageRows\" r JOIN \"CollectionCards\" c ON c.\"Id\" = r.\"Id\"";
            migrationBuilder.Sql($"""
                CREATE TEMP TABLE "__LanguageAliases" ("Alias" TEXT PRIMARY KEY, "Code" TEXT NOT NULL);
                INSERT INTO "__LanguageAliases" ("Alias", "Code") VALUES {values};

                UPDATE "CollectionCards"
                SET "Notes" = COALESCE(NULLIF("Notes", '') || char(10), '') || 'Language before cleanup: ' || "Language"
                WHERE lower(trim("Language")) NOT IN (SELECT "Alias" FROM "__LanguageAliases");

                CREATE TEMP TABLE "__LanguageRows" AS
                SELECT k."Id", k."GroupKey", k."Code",
                       ROW_NUMBER() OVER (PARTITION BY k."GroupKey" ORDER BY k."Language" = k."Code" DESC, k."AddedAt", k."Id") AS "Rank"
                FROM (SELECT c."Id", c."Language", c."AddedAt", COALESCE(a."Code", 'en') AS "Code",
                             c."CollectionId" || '|' || c."Board" || '|' || COALESCE('s:' || c."ScryfallId", 'o:' || c."OracleId") || '|' || COALESCE(a."Code", 'en') AS "GroupKey"
                      FROM "CollectionCards" c LEFT JOIN "__LanguageAliases" a ON a."Alias" = lower(trim(c."Language"))) k;

                CREATE TEMP TABLE "__LanguageMerge" AS
                WITH RECURSIVE fold("GroupKey", "Rank", "Notes", "Finishes") AS (
                    SELECT r."GroupKey", 1, c."Notes", c."FinishMetadataJson"
                    FROM {Members}
                    WHERE r."Rank" = 1 AND EXISTS (SELECT 1 FROM "__LanguageRows" o WHERE o."GroupKey" = r."GroupKey" AND o."Rank" = 2)
                    UNION ALL
                    SELECT f."GroupKey", f."Rank" + 1,
                           CASE WHEN trim(COALESCE(c."Notes", '')) = ''
                                  OR instr(char(10) || COALESCE(f."Notes", '') || char(10), char(10) || c."Notes" || char(10)) > 0
                                THEN f."Notes"
                                ELSE COALESCE(NULLIF(f."Notes", '') || char(10), '') || c."Notes" END,
                           CASE WHEN json_valid(f."Finishes") AND json_valid(c."FinishMetadataJson")
                                THEN json_patch(c."FinishMetadataJson", f."Finishes") ELSE f."Finishes" END
                    FROM fold f JOIN "__LanguageRows" r ON r."GroupKey" = f."GroupKey" AND r."Rank" = f."Rank" + 1
                    JOIN "CollectionCards" c ON c."Id" = r."Id")
                SELECT f."GroupKey", f."Notes", f."Finishes" FROM fold f
                WHERE f."Rank" = (SELECT max(m."Rank") FROM "__LanguageRows" m WHERE m."GroupKey" = f."GroupKey");

                UPDATE "CollectionCards"
                SET "Quantity" = (SELECT sum(c."Quantity") FROM {Members} WHERE r."GroupKey" = {Group}),
                    "QuantityFoil" = (SELECT sum(c."QuantityFoil") FROM {Members} WHERE r."GroupKey" = {Group}),
                    "QuantityEtched" = (SELECT sum(c."QuantityEtched") FROM {Members} WHERE r."GroupKey" = {Group}),
                    "TagsJson" = (SELECT json_group_array(t."Tag") FROM (
                        SELECT j."value" AS "Tag", min(r."Rank" * 100000 + j."key") AS "Position"
                        FROM {Members}, json_each(CASE WHEN json_valid(c."TagsJson") THEN c."TagsJson" ELSE '[]' END) j
                        WHERE r."GroupKey" = {Group} AND j."type" = 'text'
                        GROUP BY lower(j."value") ORDER BY "Tag") t),
                    "Notes" = (SELECT m."Notes" FROM "__LanguageMerge" m WHERE m."GroupKey" = {Group}),
                    "FinishMetadataJson" = (SELECT m."Finishes" FROM "__LanguageMerge" m WHERE m."GroupKey" = {Group})
                WHERE "Id" IN (SELECT r."Id" FROM "__LanguageRows" r JOIN "__LanguageMerge" m ON m."GroupKey" = r."GroupKey" WHERE r."Rank" = 1);

                DELETE FROM "CollectionCards" WHERE "Id" IN (SELECT "Id" FROM "__LanguageRows" WHERE "Rank" > 1);

                UPDATE "CollectionCards"
                SET "Language" = (SELECT r."Code" FROM "__LanguageRows" r WHERE r."Id" = "CollectionCards"."Id")
                WHERE "Language" <> (SELECT r."Code" FROM "__LanguageRows" r WHERE r."Id" = "CollectionCards"."Id");

                DROP TABLE "__LanguageMerge";
                DROP TABLE "__LanguageRows";
                DROP TABLE "__LanguageAliases";
                """);
        }

        /// <inheritdoc />
        // Merged rows and replaced languages cannot be told apart afterwards, so rolling back keeps
        // the canonical codes; the previous code accepts every one of them.
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
