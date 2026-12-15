using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>#121: a card's language is one of Scryfall's codes. Every write maps an alias to its
/// code and rejects anything else, and the migration brings stored rows onto the same list.</summary>
public sealed class CollectionLanguageTests
{
    [Theory]
    [InlineData("en", "en")]
    [InlineData("ja", "ja")]
    [InlineData("de", "de")]
    [InlineData("fr", "fr")]
    [InlineData("it", "it")]
    [InlineData("es", "es")]
    [InlineData("pt", "pt")]
    [InlineData("ko", "ko")]
    [InlineData("ru", "ru")]
    [InlineData("zhs", "zhs")]
    [InlineData("zht", "zht")]
    [InlineData("he", "he")]
    [InlineData("la", "la")]
    [InlineData("grc", "grc")]
    [InlineData("ar", "ar")]
    [InlineData("sa", "sa")]
    [InlineData("ph", "ph")]
    [InlineData("qya", "qya")]
    [InlineData("dw", "dw")]
    [InlineData("tlh", "tlh")]
    [InlineData("jp", "ja")]
    [InlineData(" JP ", "ja")]
    [InlineData("Japanese", "ja")]
    [InlineData("kr", "ko")]
    [InlineData("zh_CN", "zhs")]
    [InlineData("zh_TW", "zht")]
    [InlineData("EN", "en")]
    [InlineData("Klingon", "tlh")]
    public void A_code_or_an_alias_normalizes_to_its_scryfall_code(string value, string code) =>
        Assert.Equal(code, CollectionMetadataService.NormalizeLanguage(value));

    [Theory]
    [InlineData("xx")]
    [InlineData("en-us")]
    [InlineData("japan")]
    [InlineData("")]
    public void Anything_off_the_list_is_rejected(string value)
    {
        var error = Assert.Throws<InvalidRequestException>(() => CollectionMetadataService.NormalizeLanguage(value));
        Assert.Equal("Choose one of the listed card languages.", error.Message);
    }

    [Fact]
    public void The_migration_snapshot_maps_every_alias_as_the_live_list_does()
    {
        Assert.NotEmpty(Migrations.CanonicalCardLanguages.Aliases);
        Assert.All(Migrations.CanonicalCardLanguages.Aliases, a => Assert.Equal(a.Code, CollectionMetadataService.NormalizeLanguage(a.Alias)));
        Assert.Equal(CollectionImportFormat.LanguageCodes.Order(StringComparer.Ordinal),
            Migrations.CanonicalCardLanguages.Aliases.Select(a => a.Code).Distinct().Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_add_and_edit_language_cap_is_the_longest_alias()
    {
        Assert.Equal(CardRowLimits.Language, Migrations.CanonicalCardLanguages.Aliases.Max(a => a.Alias.Length));
        Assert.All([typeof(AddCardToCollectionRequest), typeof(CollectionMetadataRequest)], type => Assert.Equal(CardRowLimits.Language,
            type.GetConstructors().Single().GetParameters().Single(p => p.Name == "Language")
                .GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.StringLengthAttribute), false)
                .Cast<System.ComponentModel.DataAnnotations.StringLengthAttribute>().Single().MaximumLength));
    }

    // ---- Migration CanonicalCardLanguages ----

    private const string Previous = "20261215012736_MergeFinishNotes";
    private const string Collection = "11111111-1111-1111-1111-111111111111";

    private sealed record Seed(string Id, string Language, string? ScryfallId = "printing", string Oracle = "oracle", string Board = "main",
        int Quantity = 1, int Foil = 0, int Etched = 0, string? Notes = null, string Tags = "[]", string Finishes = "{}", string AddedAt = "2020-01-01");

    private static async Task<CollectionCard[]> MigrateAsync(params Seed[] rows)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Previous);
        await db.Database.ExecuteSqlRawAsync($"""
            INSERT INTO Collections (Id, UserId, Name, CreatedAt, UpdatedAt, IsDeck, Tags)
            VALUES ('{Collection}', 'owner', 'Existing', '2020-01-01', '2020-01-01', 0, '[]');
            """);
        foreach (var r in rows)
        {
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO CollectionCards (Id, CollectionId, OracleId, ScryfallId, Board, Language, Quantity, QuantityFoil, QuantityEtched, AddedAt, Notes, TagsJson, FinishMetadataJson)
                VALUES (@id, @collection, @oracle, @scryfall, @board, @language, @quantity, @foil, @etched, @added, @notes, @tags, @finishes);
                """,
                new SqliteParameter("@id", r.Id), new SqliteParameter("@collection", Collection), new SqliteParameter("@oracle", r.Oracle),
                new SqliteParameter("@scryfall", (object?)r.ScryfallId ?? DBNull.Value), new SqliteParameter("@board", r.Board),
                new SqliteParameter("@language", r.Language), new SqliteParameter("@quantity", r.Quantity), new SqliteParameter("@foil", r.Foil),
                new SqliteParameter("@etched", r.Etched), new SqliteParameter("@added", r.AddedAt), new SqliteParameter("@notes", (object?)r.Notes ?? DBNull.Value),
                new SqliteParameter("@tags", r.Tags), new SqliteParameter("@finishes", r.Finishes));
        }
        await migrator.MigrateAsync();
        return await db.CollectionCards.AsNoTracking().OrderBy(c => c.Id).ToArrayAsync();
    }

    private static string Id(int n) => $"22222222-2222-2222-2222-{n:D12}";

    [Fact]
    public async Task Stored_aliases_become_their_codes_and_codes_stay()
    {
        var rows = await MigrateAsync(
            new Seed(Id(1), "jp", "p1"), new Seed(Id(2), "zh_CN", "p2"), new Seed(Id(3), "Japanese", "p3"), new Seed(Id(4), "de", "p4"), new Seed(Id(5), "KR", "p5"));

        Assert.Equal(["ja", "zhs", "ja", "de", "ko"], rows.Select(r => r.Language));
        Assert.All(rows, r => Assert.Null(r.Notes));
    }

    [Fact]
    public async Task An_unknown_language_becomes_english_and_the_old_value_is_kept_in_the_note()
    {
        var rows = await MigrateAsync(new Seed(Id(1), "xx", "p1", Notes: "binder 2"), new Seed(Id(2), "klingonese", "p2"));

        Assert.Equal(["en", "en"], rows.Select(r => r.Language));
        Assert.Equal(["binder 2\nLanguage before cleanup: xx", "Language before cleanup: klingonese"], rows.Select(r => r.Notes));
    }

    [Fact]
    public async Task Rows_that_collide_on_a_code_merge_into_the_row_already_on_it()
    {
        var rows = await MigrateAsync(
            new Seed(Id(1), "jp", Quantity: 2, Foil: 1, Notes: "b", Tags: """["X","y"]""", AddedAt: "2019-01-01",
                Finishes: """{"nonfoil":{"Condition":"LP","Tags":["t"]},"foil":{"Condition":"MP"}}"""),
            new Seed(Id(2), "ja", Quantity: 1, Notes: "a", Tags: """["x"]""", AddedAt: "2021-01-01", Finishes: """{"nonfoil":{"Condition":"NM"}}"""),
            new Seed(Id(3), "Japanese", Quantity: 0, Etched: 3, AddedAt: "2020-01-01", Finishes: """{"etched":{"Condition":"HP"}}"""),
            new Seed(Id(4), "jp", Board: "side", Quantity: 4));

        Assert.Equal([Id(2), Id(4)], rows.Select(r => r.Id.ToString()));
        var merged = rows[0];
        Assert.Equal(("ja", 3, 1, 3), (merged.Language, merged.Quantity, merged.QuantityFoil, merged.QuantityEtched));
        Assert.Equal("a\nb\nNonfoil condition before merge: LP", merged.Notes);
        Assert.Equal(["x", "y"], JsonSerializer.Deserialize<string[]>(merged.TagsJson)!);
        using var finishes = JsonDocument.Parse(merged.FinishMetadataJson);
        Assert.Equal("NM", finishes.RootElement.GetProperty("nonfoil").GetProperty("Condition").GetString());
        Assert.Equal("t", finishes.RootElement.GetProperty("nonfoil").GetProperty("Tags")[0].GetString());
        Assert.Equal("MP", finishes.RootElement.GetProperty("foil").GetProperty("Condition").GetString());
        Assert.Equal("HP", finishes.RootElement.GetProperty("etched").GetProperty("Condition").GetString());
        Assert.Equal(("ja", "side", 4), (rows[1].Language, rows[1].Board, rows[1].Quantity));
    }

    [Fact]
    public async Task Without_a_row_on_the_code_the_earliest_row_survives_and_unpinned_rows_merge_too()
    {
        var rows = await MigrateAsync(
            new Seed(Id(1), "EN", ScryfallId: null, Quantity: 2, Notes: "later", AddedAt: "2022-01-01", Finishes: "not json"),
            new Seed(Id(2), "xx", ScryfallId: null, Quantity: 1, Notes: "first", AddedAt: "2018-01-01", Finishes: """{"nonfoil":{"Condition":"DMG"}}"""),
            new Seed(Id(3), "EN", ScryfallId: null, Oracle: "other", Quantity: 5));

        Assert.Equal([Id(2), Id(3)], rows.Select(r => r.Id.ToString()));
        Assert.Equal(("en", 3), (rows[0].Language, rows[0].Quantity));
        Assert.Equal("first\nLanguage before cleanup: xx\nlater", rows[0].Notes);
        Assert.Equal("""{"nonfoil":{"Condition":"DMG"}}""", rows[0].FinishMetadataJson);
        Assert.Equal(("en", 5), (rows[1].Language, rows[1].Quantity));
    }

    [Fact]
    public async Task An_empty_stored_language_becomes_english_without_a_note_line()
    {
        var rows = await MigrateAsync(new Seed(Id(1), "", "p1"), new Seed(Id(2), "  ", "p2", Notes: "keep"));

        Assert.Equal(["en", "en"], rows.Select(r => r.Language));
        Assert.Equal([null, "keep"], rows.Select(r => r.Notes));
    }

    [Fact]
    public async Task Merged_rows_union_the_tags_of_a_finish_both_carry_and_note_the_condition_the_survivor_replaced()
    {
        var rows = await MigrateAsync(
            new Seed(Id(1), "jp", Foil: 1, AddedAt: "2020-01-01", Finishes: """{"foil":{"Condition":"LP","Tags":["f1"," shared ",""]}}"""),
            new Seed(Id(2), "Japanese", Foil: 1, AddedAt: "2018-01-01", Finishes: """{"foil":{"Condition":"MP","Tags":["f2","Shared"]}}"""));

        var merged = Assert.Single(rows);
        Assert.Equal((Id(2), "ja", 2), (merged.Id.ToString(), merged.Language, merged.QuantityFoil));
        using var finishes = JsonDocument.Parse(merged.FinishMetadataJson);
        var foil = finishes.RootElement.GetProperty("foil");
        Assert.Equal("MP", foil.GetProperty("Condition").GetString());
        Assert.Equal(["Shared", "f1", "f2"], foil.GetProperty("Tags").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal("Foil condition before merge: LP", merged.Notes);
    }

    [Fact]
    public async Task Merged_rows_keep_the_survivors_purchase_price_and_note_each_one_it_replaced()
    {
        var rows = await MigrateAsync(
            new Seed(Id(1), "ja", Quantity: 1, Foil: 1, Etched: 1, Notes: "a", AddedAt: "2020-01-01", Finishes: """
                {"nonfoil":{"Condition":"NM","PurchasePrice":null,"Currency":null,"Tags":null},
                 "foil":{"PurchasePrice":3.00,"Currency":"USD"},
                 "etched":{"Condition":"NM","PurchasePrice":1.5,"Currency":"USD"}}
                """),
            new Seed(Id(2), "jp", Quantity: 1, Foil: 1, Etched: 1, AddedAt: "2018-01-01", Finishes: """
                {"nonfoil":{"Condition":"NM","PurchasePrice":4,"Currency":"USD","Tags":["n"]},
                 "foil":{"PurchasePrice":2.5,"Currency":"EUR"},
                 "etched":{"Condition":"NM","PurchasePrice":1.5,"Currency":"USD"}}
                """));

        var merged = Assert.Single(rows);
        Assert.Equal(Id(1), merged.Id.ToString());
        Assert.Equal("a\nNonfoil purchase price before merge: 4.00 USD\nFoil purchase price before merge: 2.50 EUR", merged.Notes);
        using var finishes = JsonDocument.Parse(merged.FinishMetadataJson);
        var root = finishes.RootElement;
        Assert.False(root.GetProperty("nonfoil").TryGetProperty("PurchasePrice", out _));
        Assert.Equal(["n"], root.GetProperty("nonfoil").GetProperty("Tags").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal((3m, "USD"), (root.GetProperty("foil").GetProperty("PurchasePrice").GetDecimal(), root.GetProperty("foil").GetProperty("Currency").GetString()));
        Assert.Equal((1.5m, "USD"), (root.GetProperty("etched").GetProperty("PurchasePrice").GetDecimal(), root.GetProperty("etched").GetProperty("Currency").GetString()));
    }

    [Fact]
    public async Task A_price_note_is_added_when_only_the_price_or_only_the_currency_differs_and_not_when_identical()
    {
        var rows = await MigrateAsync(
            new Seed(Id(1), "ja", Quantity: 1, Foil: 1, Etched: 1, Finishes: """
                {"nonfoil":{"PurchasePrice":1.00,"Currency":"USD"},
                 "foil":{"PurchasePrice":3.00,"Currency":"USD"},
                 "etched":{"PurchasePrice":1.5,"Currency":"USD"}}
                """),
            new Seed(Id(2), "jp", Quantity: 1, Foil: 1, Etched: 1, Finishes: """
                {"nonfoil":{"PurchasePrice":2.00,"Currency":"USD"},
                 "foil":{"PurchasePrice":3.00,"Currency":"EUR"},
                 "etched":{"PurchasePrice":1.5,"Currency":"USD"}}
                """));

        var merged = Assert.Single(rows);
        Assert.Equal("Nonfoil purchase price before merge: 2.00 USD\nFoil purchase price before merge: 3.00 EUR", merged.Notes);
    }

    [Fact]
    public async Task No_condition_note_is_added_when_the_merged_rows_condition_is_blank()
    {
        var rows = await MigrateAsync(
            new Seed(Id(1), "ja", Quantity: 1, Foil: 1, Finishes: """
                {"nonfoil":{"Condition":"NM"},"foil":{"Condition":"LP"}}
                """),
            new Seed(Id(2), "jp", Quantity: 1, Foil: 1, Finishes: """
                {"nonfoil":{"Condition":""},"foil":{"Condition":"   "}}
                """));

        var merged = Assert.Single(rows);
        Assert.Null(merged.Notes);
    }
}
