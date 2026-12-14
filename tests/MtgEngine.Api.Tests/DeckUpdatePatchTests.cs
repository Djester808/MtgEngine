using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// PUT /api/decks/{id} is a merge patch: a field absent from the body keeps its value, a field
/// present as null clears it. Every request here is built from JSON with the web defaults MVC
/// binds with, so the tests prove the absent/null distinction survives deserialisation.
/// </summary>
public sealed class DeckUpdatePatchTests : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly MtgEngineDbContext _db;
    private readonly CollectionService _service;
    private readonly Guid _deckId;

    private sealed class Lookup : StubScryfallService;

    public DeckUpdatePatchTests()
    {
        _connection.Open();
        _db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        var deck = new Collection("owner", "Original", isDeck: true, coverUri: "https://img/cover.jpg")
        {
            Format = "commander",
            CommanderOracleId = "commander-oracle",
            SecondaryCommanderOracleId = "partner-oracle",
            Notes = "Keep these notes",
            Tags = ["combo", "budget"],
        };
        _db.Collections.Add(deck);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        _deckId = deck.Id;
        _service = new CollectionService(_db, new Lookup(), new CardHistoryService(_db));
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private Task<DeckDetailDto> Patch(string json) =>
        _service.UpdateDeckAsync(_deckId, "owner", JsonSerializer.Deserialize<UpdateDeckRequest>(json, Web)!);

    [Fact]
    public async Task Updating_only_the_name_keeps_every_other_field()
    {
        var deck = await Patch("""{"name":"Renamed"}""");

        Assert.Equal("Renamed", deck.Name);
        Assert.Equal("https://img/cover.jpg", deck.CoverUri);
        Assert.Equal("commander", deck.Format);
        Assert.Equal("commander-oracle", deck.CommanderOracleId);
        Assert.Equal("partner-oracle", deck.SecondaryCommanderOracleId);
        Assert.Equal("Keep these notes", deck.Notes);
        Assert.Equal(["combo", "budget"], deck.Tags);
    }

    [Fact]
    public async Task Explicit_null_clears_a_field_and_absent_leaves_it()
    {
        var deck = await Patch("""{"coverUri":null,"commanderOracleId":null}""");

        Assert.Equal("Original", deck.Name);
        Assert.Null(deck.CoverUri);
        Assert.Null(deck.CommanderOracleId);
        Assert.Equal("partner-oracle", deck.SecondaryCommanderOracleId);
        Assert.Equal("commander", deck.Format);
        Assert.Equal("Keep these notes", deck.Notes);
    }

    [Fact]
    public async Task Explicit_null_clears_notes_and_tags()
    {
        var deck = await Patch("""{"notes":null,"tags":null}""");

        Assert.Null(deck.Notes);
        Assert.Empty(deck.Tags);
        Assert.Equal("commander-oracle", deck.CommanderOracleId);
    }

    [Fact]
    public async Task Tags_are_still_normalised()
    {
        var deck = await Patch($$"""{"tags":["  trimmed  ","", "{{new string('x', 80)}}"]}""");

        Assert.Equal(["trimmed", new string('x', 60)], deck.Tags);
    }

    [Theory]
    [InlineData("""{"name":null}""")]
    [InlineData("""{"name":"   "}""")]
    public async Task A_present_but_blank_name_is_rejected(string json)
    {
        var error = await Assert.ThrowsAsync<InvalidRequestException>(() => Patch(json));

        Assert.Equal("Deck name is required", error.Message);
        Assert.Equal("Original", (await _service.GetDeckAsync(_deckId, "owner"))!.Name);
    }

    [Fact]
    public async Task An_empty_body_changes_nothing()
    {
        var deck = await Patch("{}");

        Assert.Equal("Original", deck.Name);
        Assert.Equal("partner-oracle", deck.SecondaryCommanderOracleId);
        Assert.Equal(["combo", "budget"], deck.Tags);
    }

    // One server rule for every screen that changes the format (#129): commanders exist in
    // Commander (CR 903.3) and in Brawl (CR 903.12c), which keeps the partner rules (CR 903.12a,
    // 702.124a). Any other format, or none, clears both, whether or not the client sent the ids.
    [Theory]
    [InlineData("""{"format":"modern"}""")]
    [InlineData("""{"format":"oathbreaker"}""")]
    [InlineData("""{"format":null}""")]
    public async Task Leaving_the_commander_formats_clears_both_commanders(string json)
    {
        var deck = await Patch(json);

        Assert.Null(deck.CommanderOracleId);
        Assert.Null(deck.SecondaryCommanderOracleId);
    }

    // Decks saved before the format rule can be in a non-Commander format and still name a
    // commander. Only a format change applies the rule; a rename, tag or cover edit does not.
    [Theory]
    [InlineData("oathbreaker", """{"name":"Renamed only"}""")]
    [InlineData("modern", """{"tags":["kept"]}""")]
    [InlineData(null, """{"coverUri":null}""")]
    public async Task An_edit_without_a_format_keeps_a_stored_commander(string? storedFormat, string json)
    {
        await _db.Collections.Where(c => c.Id == _deckId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Format, storedFormat));

        var deck = await Patch(json);

        Assert.Equal("commander-oracle", deck.CommanderOracleId);
        Assert.Equal("partner-oracle", deck.SecondaryCommanderOracleId);
    }

    [Fact] // The same legacy deck loses them once a format is actually sent.
    public async Task Sending_a_format_to_a_legacy_deck_applies_the_rule()
    {
        await _db.Collections.Where(c => c.Id == _deckId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Format, "oathbreaker"));

        var deck = await Patch("""{"format":"oathbreaker","name":"Renamed"}""");

        Assert.Null(deck.CommanderOracleId);
        Assert.Null(deck.SecondaryCommanderOracleId);
    }

    [Theory]
    [InlineData("commander")]
    [InlineData("brawl")]
    public async Task A_commander_format_keeps_both_commanders(string format)
    {
        var deck = await Patch($$"""{"format":"{{format}}"}""");

        Assert.Equal(format, deck.Format);
        Assert.Equal("commander-oracle", deck.CommanderOracleId);
        Assert.Equal("partner-oracle", deck.SecondaryCommanderOracleId);
    }

    [Fact]
    public async Task A_commander_sent_with_a_format_that_has_none_is_not_kept()
    {
        var deck = await Patch("""{"format":"modern","commanderOracleId":"another"}""");

        Assert.Null(deck.CommanderOracleId);
    }

    [Theory]
    [InlineData("modern", null)]
    [InlineData("brawl", "commander-oracle")]
    public async Task Creating_a_deck_applies_the_same_format_rule(string format, string? expected)
    {
        var deck = await _service.CreateDeckAsync("owner", new CreateDeckRequest("New", Format: format, CommanderOracleId: "commander-oracle"));

        Assert.Equal(expected, deck.CommanderOracleId);
    }

    [Fact]
    public async Task A_patch_that_does_not_touch_format_keeps_the_secondary_commander()
    {
        var deck = await Patch("""{"notes":"New notes"}""");

        Assert.Equal("New notes", deck.Notes);
        Assert.Equal("partner-oracle", deck.SecondaryCommanderOracleId);
    }

    [Fact]
    public void Presence_flags_are_neither_bound_nor_serialised()
    {
        var request = JsonSerializer.Deserialize<UpdateDeckRequest>("""{"hasName":true,"hasNotes":true}""", Web)!;
        Assert.False(request.HasName);
        Assert.False(request.HasNotes);

        var json = JsonSerializer.Serialize(new UpdateDeckRequest { Name = "Deck" }, Web);
        Assert.DoesNotContain("has", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_new_secondary_commander_is_saved_and_an_explicit_null_clears_it()
    {
        Assert.Equal("new-partner", (await Patch("""{"secondaryCommanderOracleId":"new-partner"}""")).SecondaryCommanderOracleId);

        var cleared = await Patch("""{"secondaryCommanderOracleId":null}""");

        Assert.Null(cleared.SecondaryCommanderOracleId);
        Assert.Equal("commander-oracle", cleared.CommanderOracleId);
    }

    // The DTO stopped being a positional record; its DataAnnotations caps must still reach MVC's validator.
    [Theory]
    [InlineData("name", "\"\"")]
    [InlineData("format", "\"0123456789012345678901234567890123456789x\"")]
    [InlineData("tags", "[\"0\",\"1\",\"2\",\"3\",\"4\",\"5\",\"6\",\"7\",\"8\",\"9\",\"10\",\"11\",\"12\",\"13\",\"14\",\"15\",\"16\",\"17\",\"18\",\"19\",\"20\",\"21\",\"22\",\"23\",\"24\",\"25\",\"26\",\"27\",\"28\",\"29\",\"30\",\"31\",\"32\",\"33\",\"34\",\"35\",\"36\",\"37\",\"38\",\"39\",\"40\",\"41\",\"42\",\"43\",\"44\",\"45\",\"46\",\"47\",\"48\",\"49\",\"50\"]")]
    public void Over_limit_values_fail_model_validation(string property, string jsonValue)
    {
        var request = JsonSerializer.Deserialize<UpdateDeckRequest>($"{{\"{property}\":{jsonValue}}}", Web)!;
        var results = new List<ValidationResult>();

        Assert.False(Validator.TryValidateObject(request, new ValidationContext(request), results, validateAllProperties: true));
        Assert.Contains(results, r => r.MemberNames.Contains(property, StringComparer.OrdinalIgnoreCase));
    }

    // Only the caller's own deck can be patched: a missing id, another user's deck and the caller's
    // own non-deck collection are all "not found", and the targeted row is left untouched.
    [Theory]
    [InlineData("missing")]
    [InlineData("another-users-deck")]
    [InlineData("own-collection")]
    public async Task Only_the_callers_own_deck_can_be_patched(string target)
    {
        var other = new Collection("someone-else", "Their deck", isDeck: true);
        var binder = new Collection("owner", "Binder", isDeck: false);
        _db.Collections.AddRange(other, binder);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var id = target switch
        {
            "another-users-deck" => other.Id,
            "own-collection" => binder.Id,
            _ => Guid.NewGuid(),
        };

        await Assert.ThrowsAsync<ResourceNotFoundException>(() =>
            _service.UpdateDeckAsync(id, "owner", JsonSerializer.Deserialize<UpdateDeckRequest>("""{"name":"Hijacked"}""", Web)!));

        var names = await _db.Collections.AsNoTracking().Select(c => c.Name).ToListAsync();
        Assert.Equal(["Binder", "Original", "Their deck"], names.Order());
    }
}
