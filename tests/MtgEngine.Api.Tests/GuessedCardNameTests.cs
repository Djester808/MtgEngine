using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;
using static MtgEngine.Api.Tests.ImportCatalog;

namespace MtgEngine.Api.Tests;

// Real catalogue, HTTP fallback, ranking and SQLite. Only the two sites and the model are scripted.
public sealed class GuessedCardNameTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("guessed-names-").FullName;
    private readonly ApiFactory _api;
    private readonly WebApplicationFactory<Program> _host;
    private readonly IServiceScope _scope;
    private readonly Model _model = new();
    private readonly Site _site = new();

    public GuessedCardNameTests()
    {
        _api = new ApiFactory(("BulkData:Directory", _dir), ("ScryfallCache:Directory", Path.Combine(_dir, "cache")));
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.AddSingleton<IAnthropicClient>(_model);
            services.AddHttpClient("ScryfallApi").ConfigurePrimaryHttpMessageHandler(() => _site);
            services.AddHttpClient("EdhrecApi").ConfigurePrimaryHttpMessageHandler(() => _site);
        }));
        _scope = _host.Services.CreateScope();
    }

    private T Get<T>() where T : notnull => _scope.ServiceProvider.GetRequiredService<T>();

    private const string Legend = "Legendary Creature — Goblin";
    private static object Card(int n, string name, string type = "Artifact", bool art = true, string? text = null, string? usd = null) => new
    {
        oracle_text = text,
        prices = new { usd },
        id = Id(n),
        oracle_id = Oracle(n),
        name,
        type_line = type,
        legalities = new { commander = "legal" },
        color_identity = type == Legend ? new[] { "R" } : Array.Empty<string>(),
        set = "tst",
        set_name = "Test",
        collector_number = n.ToString(System.Globalization.CultureInfo.InvariantCulture),
        finishes = new[] { "nonfoil" },
        image_uris = new { normal = art ? "https://img.invalid/card.jpg" : null },
    };

    private object[] _editions = [];

    private async Task LoadAsync(params object[] others)
    {
        var lines = others.Prepend(Card(1, "Krenko, Mob Boss", Legend)).Select(c => JsonSerializer.Serialize(c)).ToArray();
        await File.WriteAllLinesAsync(Path.Combine(_dir, "oracle_cards.json"), lines);
        await File.WriteAllLinesAsync(Path.Combine(_dir, "default_cards.json"), lines.Concat(_editions.Select(p => JsonSerializer.Serialize(p))));
        await Get<BulkDataService>().RebuildIndexesAsync();
    }

    private sealed class Site : HttpMessageHandler
    {
        public Dictionary<int, object[]> Editions { get; } = [];
        public string[] Pool { get; set; } = ["Sol Rung", "Mind-Stone"];
        public Func<Task>? OnPool { get; set; }
        public bool Down { get; set; }
        /// <summary>When set, EDHREC has no leader page and Scryfall's search names these.</summary>
        public object[]? Leaders { get; set; }
        public bool FailPrintings { get; set; }
        public string[] FailFor { get; set; } = [Oracle(4), Oracle(6)];
        public List<string> Names { get; } = [];

        private static string Search(string oracleId) => $"/cards/search?q=oracleid:{oracleId}&unique=prints&order=released&dir=desc";

        private static object Page(string[] names) => new
        {
            container = new
            {
                json_dict = new { cardlists = new[] { new { cardviews = names.Select(name => new { name }) } } },
            },
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
            if (path == "/pages/commanders/krenko-mob-boss.json" && OnPool is { } refresh)
                await refresh();
            const string prefix = "/cards/named?fuzzy=";
            if (path.StartsWith(prefix, StringComparison.Ordinal))
                Names.Add(path[prefix.Length..]);
            if (Down)
                throw new HttpRequestException("Scryfall does not answer.");
            if (FailPrintings && FailFor.Any(id => path == Search(id)))
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            foreach (var (number, dataRows) in Editions)
                if (path == Search(Oracle(number)))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { data = dataRows }) };
            var printing = path == Search(Oracle(3)) ? Card(3, "Sol Ring")
                : path == Search(Oracle(4)) ? Card(4, "Mind Stone")
                : path == Search(Oracle(6)) ? Card(6, "Urza's Mine", "Land")
                : null;
            if (printing is not null)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { data = new[] { printing } }) };
            object? data = path switch
            {
                "/pages/commanders.json" when Leaders is not null => null,
                "/cards/search?q=is:commander+game:paper&order=edhrec&dir=asc&unique=cards" when Leaders is not null => new { data = Leaders },
                "/pages/commanders.json" => Page(["Krenko Mob Boos", "Krenko Mob Boss"]),
                "/pages/commanders/krenko-mob-boss.json" => Page(Pool),
                prefix + "Krenko Mob Boos" => Card(2, "Krenko, Tin Street Kingpin", Legend),
                prefix + "Krenko Mob Boss" => Card(1, "Krenko, Mob Boss", Legend),
                prefix + "Old Rock" => Card(12, "Rock Wolf", "Creature — Goblin Wolf"),
                prefix + "Sol Rung" => Card(3, "Sol Ring"),
                prefix + "Mind-Stone" => Card(4, "Mind Stone"),
                prefix + "Command Towel" => Card(5, "Command Tower", "Land"),
                prefix + "Urzas Mine" => Card(6, "Urza's Mine", "Land"),
                prefix + "Waste-Land" => Card(10, "Wasteland", "Land"),
                prefix + "Mountain" => Card(7, "Mountain Valley", "Land"),
                prefix + "Fire" => Card(13, "Fire // Ice"),
                prefix + "Cut" => Card(15, "Cut // Ribbons"),
                _ => null,
            };
            return data is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(data) };
        }
    }

    private sealed class Model : IAnthropicClient
    {
        public string Scan { get; set; } = "Sol Rung";
        public string BuildPrompt { get; private set; } = "";
        public string Prompt { get; private set; } = "";
        public string[] Main { get; set; } = ["Sol Rung"];
        public List<string> Operations { get; } = [];

        public Task<string> SendAsync(AnthropicRequest request, CancellationToken ct = default)
        {
            Prompt = AiFakes.PromptOf(request);
            Operations.Add(request.Operation);
            if (request.Operation == "AI build")
                BuildPrompt = Prompt;
            object answer = request.Operation switch
            {
                "AI build" => new { main = Main, substitutes = new[] { "Mind-Stone" } },
                "suggestions" => new { reasons = new[] { new { name = "Mind Stone", cardQuote = "Draw a card", reason = "Draws a card." } } },
                "suggestions (doctrine)" => new { checks = Array.Empty<object>() },
                "AI build assessment" => new { verdict = "Playable" },
                "commander suggestions" => new { commanders = Picks("Krenko Mob Boos", "Krenko Mob Boss") },
                "commander analysis" => new { },
                "deck-scoring" => new
                {
                    scores = new[] { "Sol Ring", "Mind Stone" }
                        .Where(name => Prompt.Contains($"- {name} |", StringComparison.Ordinal))
                        .Select(name => new { name, score = 80 }),
                },
                "single-card scoring" => new { score = 70, reason = "Draw" },
                "mana-tune" => new { landSuggestions = Picks("Command Towel", "Urzas Mine") },
                "vision" => new { cardName = Scan, collectorNumber = "3", setName = "Test" },
                _ => throw new InvalidOperationException(request.Operation),
            };
            return Task.FromResult(JsonSerializer.Serialize(new
            {
                content = new[] { new { type = "text", text = JsonSerializer.Serialize(answer) } },
            }));
        }

        private static object[] Picks(params string[] names) => [.. names.Select(name => new { name })];

        public Task<string> StreamTextAsync(
            AnthropicRequest request,
            Func<string, Task> onText,
            Func<int, Task>? onThinking = null,
            CancellationToken ct = default) =>
            SendAsync(request, ct);
    }

    private async Task<Collection> DeckAsync(bool localPrinting = true, string? usd = null, params object[] more)
    {
        // The index skips artless printings but keeps the oracle card.
        await LoadAsync([Card(3, "Sol Ring"), Card(4, "Mind Stone", art: localPrinting, usd: usd), Card(8, "Old Rock"), .. more]);
        var deck = new Collection("player", "Goblins", isDeck: true)
        {
            Format = "commander",
            CommanderOracleId = Oracle(1),
            Cards = [new CollectionCard { OracleId = Oracle(8), Quantity = 1, Board = "main" }],
        };
        var db = Get<MtgEngineDbContext>();
        db.Collections.Add(deck);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return deck;
    }

    [Fact]
    public async Task Build_skips_the_guess_even_when_its_id_is_local_and_plans_the_substitute()
    {
        var deck = await DeckAsync();
        var plan = await Get<IAiBuildService>().PlanDeckAsync(deck.Id, deck.UserId, new AiBuildRequest { CommanderOracleId = Oracle(1) });

        Assert.Equal(Oracle(4), Assert.Single(plan.Cards).OracleId);
        Assert.Equal(1, plan.SkippedByReason["unknown-card"]);
        Assert.Equal(["Sol Rung", "Mind-Stone"], _site.Names);
    }

    [Fact]
    public async Task A_failed_printing_lookup_keeps_the_unpinned_pick_unless_a_price_must_be_checked()
    {
        var deck = await DeckAsync(localPrinting: false);
        _site.FailPrintings = true;
        var builder = Get<IAiBuildService>();
        var request = new AiBuildRequest { CommanderOracleId = Oracle(1) };
        var plan = await builder.PlanDeckAsync(deck.Id, deck.UserId, request);
        var pick = Assert.Single(plan.Cards);
        Assert.Equal(Oracle(4), pick.OracleId);
        Assert.Null(pick.ScryfallId);

        var budget = await builder.PlanDeckAsync(deck.Id, deck.UserId, request with { PriceRange = "budget" });
        Assert.Empty(budget.Cards);
        // The other is the model's guessed name.
        Assert.Equal(new Dictionary<string, int> { ["printing-unavailable"] = 1, ["unknown-card"] = 1 }, budget.SkippedByReason);
    }

    [Fact]
    public async Task A_swap_without_a_price_limit_is_applied_unpinned_while_the_search_is_down()
    {
        var deck = await DeckAsync(localPrinting: false);
        _site.FailPrintings = true;

        var result = await Get<IAiBuildService>().ApplySwapsAsync(deck.Id, deck.UserId,
            new AiApplySwapsRequest { Swaps = [new CardSwapDto { Out = "Old Rock", In = "Mind Stone" }] });

        Assert.Single(result.Swaps);
        var row = await Get<MtgEngineDbContext>().CollectionCards.AsNoTracking().SingleAsync();
        Assert.Equal((Oracle(4), null), (row.OracleId, row.ScryfallId));
    }

    [Fact]
    public async Task A_budget_swap_with_an_answering_search_is_applied_and_pinned()
    {
        var deck = await DeckAsync(usd: "0.10");

        var result = await Get<IAiBuildService>().ApplySwapsAsync(deck.Id, deck.UserId,
            new AiApplySwapsRequest { PriceRange = "budget", Swaps = [new CardSwapDto { Out = "Old Rock", In = "Mind Stone" }] });

        Assert.Single(result.Swaps);
        var row = await Get<MtgEngineDbContext>().CollectionCards.AsNoTracking().SingleAsync();
        Assert.Equal((Oracle(4), Id(4)), (row.OracleId, row.ScryfallId));
    }

    [Fact]
    public async Task A_basic_land_stays_in_a_capped_build_while_the_search_is_down()
    {
        var deck = await DeckAsync(more: Card(16, "Mountain", "Basic Land — Mountain", art: false));
        _model.Main = ["Mountain"];
        _site.FailPrintings = true;
        _site.FailFor = [Oracle(16)];

        var plan = await Get<IAiBuildService>().PlanDeckAsync(deck.Id, deck.UserId,
            new AiBuildRequest { CommanderOracleId = Oracle(1), PriceRange = "budget" });

        Assert.Contains(plan.Cards, c => c.OracleId == Oracle(16) && c.ScryfallId is null);
        Assert.DoesNotContain("printing-unavailable", plan.SkippedByReason.Keys);
    }

    [Fact]
    public async Task A_failed_printing_lookup_still_puts_the_commander_card_in_the_deck()
    {
        var deck = await DeckAsync(localPrinting: false);
        _site.FailPrintings = true;
        var db = Get<MtgEngineDbContext>();
        (await db.Collections.SingleAsync()).SecondaryCommanderOracleId = Oracle(4);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await Get<IAiBuildService>().BuildDeckAsync(deck.Id, deck.UserId, new AiBuildRequest { CommanderOracleId = Oracle(1) });

        var row = await db.CollectionCards.AsNoTracking().SingleAsync(c => c.OracleId == Oracle(4));
        Assert.Null(row.ScryfallId);
    }

    [Fact]
    public async Task A_scan_keeps_the_card_it_read_when_the_printing_lookup_failed()
    {
        await LoadAsync(Card(4, "Mind Stone", art: false));
        _site.FailPrintings = true;
        _model.Scan = "Mind Stone";

        var scan = await Get<CardVisionService>().IdentifyCardAsync(TestImages.ScanFrame, CancellationToken.None);

        Assert.Equal(("Mind Stone", Oracle(4), "3", true), (scan.CardName, scan.OracleId, scan.CollectorNumber, scan.Verified));
        Assert.Equal((null, null), (scan.ScryfallId, scan.SetCode));
    }

    [Fact]
    public async Task A_budget_swap_cannot_remove_the_original_card_when_the_price_lookup_failed()
    {
        var deck = await DeckAsync(localPrinting: false);
        _site.FailPrintings = true;
        var request = new AiApplySwapsRequest
        {
            PriceRange = "budget",
            Swaps = [new CardSwapDto { Out = "Old Rock", In = "Mind Stone" }],
        };

        var result = await Get<IAiBuildService>().ApplySwapsAsync(deck.Id, deck.UserId, request);

        Assert.Empty(result.Swaps);
        Assert.Equal(new Dictionary<string, int> { ["printing-unavailable"] = 1 }, result.RejectedByReason);
        Assert.Equal(Oracle(8), (await Get<MtgEngineDbContext>().CollectionCards.SingleAsync()).OracleId);
    }

    [Fact]
    public async Task A_catalogue_refresh_cannot_turn_a_guessed_card_into_a_tribe_or_a_tribal_pick()
    {
        var deck = await DeckAsync();
        // The legal list still says Old Rock when the catalogue changes during the EDHREC read.
        // Its fuzzy answer would introduce Wolf from the brief and also qualify as a Goblin.
        _site.OnPool = () => LoadAsync(Card(3, "Sol Ring"), Card(4, "Mind Stone"), Card(8, "New Rock"));
        var request = new AiBuildRequest { CommanderOracleId = Oracle(1), Brief = "Wolf tribal" };

        var plan = await Get<IAiBuildService>().PlanDeckAsync(deck.Id, deck.UserId, request);

        Assert.Equal(Oracle(4), Assert.Single(plan.Cards).OracleId);
        Assert.Contains("── GOBLIN CARDS (1)", _model.BuildPrompt);
        Assert.DoesNotContain("Rock Wolf", _model.BuildPrompt);
        Assert.Equal(["Old Rock", "Sol Rung", "Mind-Stone"], _site.Names);
    }

    [Fact]
    public async Task A_guessed_swap_leaves_the_card_available_for_the_next_swap()
    {
        var deck = await DeckAsync();
        var request = new AiApplySwapsRequest
        {
            Swaps =
            [
                new CardSwapDto { Out = "Old Rock", In = "Sol Rung" },
                new CardSwapDto { Out = "Old Rock", In = "Mind-Stone" },
            ],
        };

        var result = await Get<IAiBuildService>().ApplySwapsAsync(deck.Id, deck.UserId, request);

        Assert.Equal(1, result.RejectedByReason["unknown-card"]);
        Assert.Equal("Mind Stone", Assert.Single(result.Swaps).In);
        Assert.Equal(Oracle(4), (await Get<MtgEngineDbContext>().CollectionCards.SingleAsync()).OracleId);
        Assert.Equal(["Sol Rung", "Mind-Stone"], _site.Names);
    }

    [Fact]
    public async Task Seeding_skips_a_guessed_leader_pool_card_and_basic_land()
    {
        // Forty real picks prevent supplementation and all fit in the sample of 63.
        var filler = Enumerable.Range(10, 39).ToArray();
        _site.Pool = [.. _site.Pool, .. filler.Select(n => $"Rock {n}")];
        await LoadAsync([Card(9, "Forest", "Basic Land — Forest"), .. filler.Select(n => Card(n, $"Rock {n}"))]);

        await Get<ICommanderSeeder>().SeedAsync(1, 1, CancellationToken.None);

        var db = Get<MtgEngineDbContext>();
        Assert.Equal(Oracle(1), (await db.Collections.SingleAsync()).CommanderOracleId);
        var main = await db.CollectionCards.Where(c => c.Board == "main").ToDictionaryAsync(c => c.OracleId, c => c.Quantity);
        Assert.Equal(filler.Select(Oracle).Append(Oracle(4)).Append(Oracle(9)).Order(), main.Keys.Order());
        Assert.Equal(1, main[Oracle(4)]);
        Assert.Equal(36, main[Oracle(9)]);
        Assert.Equal(
            ["Plains", "Island", "Swamp", "Mountain", "Krenko Mob Boos", "Krenko Mob Boss", "Sol Rung", "Mind-Stone"],
            _site.Names);
    }

    [Theory]
    [InlineData("art", false, "leader-art")]
    [InlineData("art", true, "leader-art")]
    [InlineData("crop", false, "leader-grid")]
    public async Task A_seeded_deck_takes_the_leaders_webp_art_or_else_the_whole_card(string artKey, bool perFace, string cover)
    {
        var filler = Enumerable.Range(10, 40).ToArray();
        _site.Pool = [.. filler.Select(n => $"Rock {n}")];
        await LoadAsync([Card(9, "Forest", "Basic Land — Forest"), .. filler.Select(n => Card(n, $"Rock {n}"))]);
        var pictures = new Dictionary<string, string> { ["grid"] = "leader-grid", [artKey] = "leader-art" };
        _site.Leaders =
        [
            new Dictionary<string, object>
            {
                ["oracle_id"] = Oracle(1),
                ["name"] = "Krenko, Mob Boss",
                ["color_identity"] = new[] { "R" },
                [perFace ? "card_faces" : "image_uris"] = perFace ? new[] { new { image_uris = pictures } } : pictures,
            },
        ];

        // Scryfall's list is asked only when EDHREC names fewer than half of the leaders wanted.
        await Get<ICommanderSeeder>().SeedAsync(2, 1, CancellationToken.None);

        Assert.Equal(cover, (await Get<MtgEngineDbContext>().Collections.SingleAsync()).CoverUri);
    }

    [Fact]
    public async Task A_guessed_eligible_commander_is_unknown_but_the_other_spelling_survives()
    {
        await LoadAsync();
        var result = await Get<ICommanderSuggestionService>().SuggestAsync("player", new CommanderSuggestionRequest());

        Assert.Equal(Oracle(1), Assert.Single(result.Commanders).OracleId);
        Assert.Equal(1, result.SkippedByReason["unknown-card"]);
        Assert.Equal(["Krenko Mob Boos", "Krenko Mob Boss"], _site.Names);
    }

    [Fact]
    public async Task Only_the_real_EDHREC_match_reaches_the_ranked_suggestions()
    {
        // Neither candidate is in the local latest-set or fallback pool.
        await LoadAsync();
        var result = await Get<IDeckSuggestionsService>().GetSuggestionsAsync(new DeckSuggestionsRequest { CommanderOracleId = Oracle(1) });

        Assert.Equal("Mind Stone", Assert.Single(result.TopSynergy).Name);
        Assert.Equal(["Sol Rung", "Mind-Stone"], _site.Names);
    }

    [Theory]
    [InlineData("suggestions", 4)]
    [InlineData("mana-tune", 6)]
    public async Task An_unpinned_suggestion_after_an_outage_is_served_for_a_minute_and_then_pinned(string kind, int card)
    {
        await LoadAsync(Card(4, "Mind Stone", art: false, text: "Draw a card."));
        async Task<string?> PinAsync()
        {
            if (kind == "mana-tune")
            {
                var advice = await Get<IManaFineTuneService>().GetFineTuneAsync(new ManaFineTuneRequest());
                return Assert.Single(advice.LandSuggestions).ScryfallId;
            }
            var picks = await Get<IDeckSuggestionsService>().GetSuggestionsAsync(new DeckSuggestionsRequest { CommanderOracleId = Oracle(1) });
            return Assert.Single(picks.LatestSet.Concat(picks.TopSynergy)).ScryfallId;
        }

        _site.FailPrintings = true;
        Assert.Null(await PinAsync());
        var paid = _model.Operations.ToArray();
        if (kind == "suggestions")
            Assert.Contains("suggestions (doctrine)", paid);

        // Within the minute: the stored answer, and no scoring, reason or judge call.
        _site.FailPrintings = false;
        Assert.Null(await PinAsync());
        Assert.Equal(paid, _model.Operations);

        await AgeByAMinuteAsync(kind);
        Assert.Equal(Id(card), await PinAsync());

        // A complete answer is kept for longer than the minute.
        _site.FailPrintings = true;
        await AgeByAMinuteAsync(kind);
        Assert.Equal(Id(card), await PinAsync());
    }

    private async Task AgeByAMinuteAsync(string kind)
    {
        var db = Get<MtgEngineDbContext>();
        foreach (var row in await db.AiResponseCache.Where(c => c.Kind == kind).ToListAsync())
            row.CreatedAt = row.CreatedAt.AddMinutes(-1);
        await db.SaveChangesAsync();
    }

    // Whichever of the two is asked about first, one case has a good answer after the failed one.
    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public async Task One_failed_lookup_among_answered_ones_is_still_asked_about_again(int down)
    {
        await LoadAsync(Card(3, "Sol Ring", art: false), Card(4, "Mind Stone", art: false));
        _site.Pool = ["Sol Ring", "Mind-Stone"];
        _site.FailPrintings = true;
        _site.FailFor = [Oracle(down)];
        async Task<(string?, string?)> PinsAsync()
        {
            var picks = await Get<IDeckSuggestionsService>().GetSuggestionsAsync(new DeckSuggestionsRequest { CommanderOracleId = Oracle(1) });
            var all = picks.LatestSet.Concat(picks.TopSynergy).Concat(picks.GameChangers).ToArray();
            return (all.Single(c => c.Name == "Sol Ring").ScryfallId, all.Single(c => c.Name == "Mind Stone").ScryfallId);
        }

        Assert.Equal(down == 3 ? (null, Id(4)) : (Id(3), null), await PinsAsync());

        _site.FailPrintings = false;
        await AgeByAMinuteAsync("suggestions");
        Assert.Equal((Id(3), Id(4)), await PinsAsync());
    }

    [Fact]
    public async Task Synergy_scores_with_only_the_confirmed_deck_context()
    {
        await LoadAsync(Card(8, "Old Rock"), Card(10, "Wasteland", "Land"), Card(11, "Waste Land", "Land"));
        var result = await Get<ISynergyService>().GetSynergyAsync(new SynergyRequest
        {
            CommanderOracleId = Oracle(1),
            CardOracleId = Oracle(8),
            DeckCardNames = ["Sol Rung", "Mind-Stone", "Waste-Land", "Wasteland", "Waste Land"],
        });

        Assert.Equal(70, result.Score);
        Assert.Contains("Other cards already in the deck (3):\nMind Stone, Wasteland, Waste Land", _model.Prompt);
        Assert.DoesNotContain("Sol Ring", _model.Prompt);
        Assert.Equal(["Sol Rung", "Mind-Stone", "Waste-Land"], _site.Names);
    }

    [Fact]
    public async Task Mana_advice_omits_guesses_from_both_the_deck_and_the_offered_lands()
    {
        await LoadAsync(Card(5, "Command Tower", "Land"), Card(6, "Urza's Mine", "Land"));
        var result = await Get<IManaFineTuneService>().GetFineTuneAsync(new ManaFineTuneRequest
        {
            DeckCardNames = ["Sol Rung", "Mind-Stone"],
        });

        Assert.Contains("Cards in deck: Mind Stone", _model.Prompt);
        Assert.DoesNotContain("Sol Ring", _model.Prompt);
        Assert.Equal(Id(6), Assert.Single(result.LandSuggestions).ScryfallId);
        Assert.Equal(["Sol Rung", "Mind-Stone", "Command Towel", "Urzas Mine"], _site.Names);
    }

    [Fact]
    public async Task Vision_returns_a_guess_as_read_and_unverified_but_verifies_a_punctuation_variant()
    {
        await LoadAsync(Card(3, "Sol Ring"), Card(4, "Mind Stone"));
        var scanner = Get<CardVisionService>();
        var guess = await scanner.IdentifyCardAsync(TestImages.ScanFrame, CancellationToken.None);
        Assert.Equal(new CardVisionResult { CardName = "Sol Rung", CollectorNumber = "3", Verified = false }, guess);

        _model.Scan = "Mind-Stone";
        var match = await scanner.IdentifyCardAsync(TestImages.ScanFrame, CancellationToken.None);
        Assert.True(match.Verified);
        Assert.Equal(("Mind Stone", Oracle(4), Id(4), "tst"), (match.CardName, match.OracleId, match.ScryfallId, match.SetCode));
        Assert.Equal(["Sol Rung", "Mind-Stone"], _site.Names);
    }

    // "Fire" and "Cut" lead one card and are on the back of another: the catalogue gives them to the first.
    [Theory]
    [InlineData("Fire", "Fire // Ice", 13)]
    [InlineData("Cut", "Cut // Ribbons", 15)]
    public async Task A_front_face_the_catalogue_knows_is_the_card_for_an_AI_caller_and_the_scan(string face, string whole, int n)
    {
        await LoadAsync(Card(8, "Old Rock"), Card(n, whole), Card(n + 1, $"Film Student // {face}"));

        await Get<ISynergyService>().GetSynergyAsync(new SynergyRequest
        {
            CommanderOracleId = Oracle(1),
            CardOracleId = Oracle(8),
            DeckCardNames = [face],
        });
        Assert.Contains($"Other cards already in the deck (1):\n{whole}", _model.Prompt);

        _model.Scan = face;
        var scan = await Get<CardVisionService>().IdentifyCardAsync(TestImages.ScanFrame, CancellationToken.None);
        Assert.Equal((whole, Oracle(n), true), (scan.CardName, scan.OracleId, scan.Verified));
        Assert.Empty(_site.Names);
    }

    [Fact]
    public async Task A_curly_apostrophe_needs_no_answer_from_Scryfall()
    {
        await LoadAsync(Card(14, "Urza's Saga", "Land"));
        _site.Down = true;

        await Get<IManaFineTuneService>().GetFineTuneAsync(new ManaFineTuneRequest { DeckCardNames = ["Urza’s Saga"] });
        Assert.Contains("Cards in deck: Urza's Saga", _model.Prompt);

        _model.Scan = "Urza’s Saga";
        var scan = await Get<CardVisionService>().IdentifyCardAsync(TestImages.ScanFrame, CancellationToken.None);
        Assert.Equal(("Urza's Saga", Oracle(14), true), (scan.CardName, scan.OracleId, scan.Verified));
    }

    private static object Edition(int id, string set, string date, string usd, int oracle = 4, string? special = null) => new
    {
        oracle_id = Oracle(oracle),
        id = Id(id),
        name = oracle == 4 ? "Mind Stone" : "Urza's Mine",
        set,
        set_name = set,
        collector_number = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
        set_type = special == "memorabilia" ? "memorabilia" : "expansion",
        border_color = special == "gold" ? "gold" : "black",
        oversized = special == "oversized",
        promo = special == "promo",
        released_at = date,
        image_uris = new { normal = set + "-front", small = set + "-small", art_crop = set + "-art" },
        artist = set + "-artist",
        rarity = set + "-rarity",
        prices = new { usd },
        finishes = new[] { "nonfoil" },
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_newer_printing_does_not_move_a_row_with_no_printing_or_a_stored_gold_copy(bool deck)
    {
        _editions = [Edition(40, "reg", "2026-01-01", "2"), Edition(41, "gld", "2026-01-01", "1", special: "gold")];
        await LoadAsync(Card(4, "Mind Stone", usd: "8"));
        var db = Get<MtgEngineDbContext>();
        var target = new Collection("player", "Rocks", isDeck: deck);
        var held = new CollectionCard(target.Id, Oracle(4), Id(41), 2) { PriceUsdAtAdd = 7m };
        var unpinned = new CollectionCard(target.Id, Oracle(4), null, 3, board: deck ? "side" : "main") { PriceUsdAtAdd = 6m };
        db.Collections.Add(target);
        db.CollectionCards.AddRange(held, unpinned);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var service = Get<ICollectionService>();
        var rows = deck ? (await service.GetDeckAsync(target.Id, "player", default))!.Cards
            : (await service.GetCollectionAsync(target.Id, "player", default))!.Cards;
        var saved = Assert.Single(rows, r => r.Id == held.Id);
        Assert.Equal((Id(41), 2, 7m), (saved.ScryfallId, saved.Quantity, saved.PriceUsdAtAdd));
        Assert.Equal(("gld", "gld-artist", "gld-art"), (saved.CardDetails?.SetCode, saved.CardDetails?.Artist, saved.CardDetails?.ImageUriArtCrop));
        var old = Assert.Single(rows, r => r.Id == unpinned.Id);
        Assert.Equal((null, 3, 6m), (old.ScryfallId, old.Quantity, old.PriceUsdAtAdd));
        // Still the oracle record, not the newer printing the picker now puts first.
        Assert.Equal(("tst", 8m), (old.CardDetails?.SetCode, old.CardDetails?.Prices?.Usd));
    }

    [Fact]
    public async Task Both_imports_prefer_regular_but_keep_a_named_promo()
    {
        _editions = [Edition(40, "reg", "2025-01-01", "2"), Edition(41, "prm", "2026-01-01", "1", special: "promo")];
        await LoadAsync(Card(4, "Mind Stone", art: false));
        const string list = "1 Mind Stone\n2 Mind Stone (PRM) 41";
        var deck = await Get<DeckImportService>().ImportAsync("player", new(Text: list), default);
        Assert.Equal(Id(40), Assert.Single(deck.Deck.Cards, r => r.Quantity == 1).ScryfallId);
        Assert.Equal(Id(41), Assert.Single(deck.Deck.Cards, r => r.Quantity == 2).ScryfallId);

        var target = new Collection("player", "Binder");
        var db = Get<MtgEngineDbContext>();
        db.Collections.Add(target);
        await db.SaveChangesAsync();
        using var file = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(list));
        var preview = await Get<CollectionImportService>().PreviewAsync(target.Id, "player", file, file.Length, null, default);
        Assert.Equal([Id(40), Id(41)], preview.Rows[0].Candidates.Select(p => p.ScryfallId));
        Assert.Equal(Id(41), preview.Rows[1].Match?.ScryfallId);
    }

    [Fact]
    public async Task A_live_only_deck_import_printing_supplies_its_own_display_and_price_at_add()
    {
        await LoadAsync(Card(4, "Mind Stone", art: false, usd: "9"));
        _site.Editions[4] = [Edition(40, "reg", "2025-01-01", "2")];
        var result = await Get<DeckImportService>().ImportAsync("player", new(Text: "1 Mind Stone"), default);
        var row = Assert.Single(result.Deck.Cards);
        Assert.Equal(Id(40), row.ScryfallId);
        Assert.Equal("reg-art", row.CardDetails?.ImageUriArtCrop);
        Assert.Equal("reg-artist", row.CardDetails?.Artist);
        Assert.Equal(2m, row.PriceUsdAtAdd);
    }

    [Theory]
    [InlineData("gold")]
    [InlineData("oversized")]
    [InlineData("memorabilia")]
    public async Task A_budget_plan_and_swap_use_the_cheapest_playable_copy_and_its_crop(string special)
    {
        _editions =
        [
            Edition(40, "reg", "2025-01-01", "2.75"),
            Edition(41, "alt", "2020-01-01", "2"),
            Edition(42, "bad", "2026-01-01", "0.25", special: special),
        ];
        var deck = await DeckAsync(localPrinting: false);
        _model.Main = ["Mind Stone"];
        var builder = Get<IAiBuildService>();
        var plan = await builder.PlanDeckAsync(deck.Id, deck.UserId, new AiBuildRequest { CommanderOracleId = Oracle(1), PriceRange = "budget" });
        var pick = Assert.Single(plan.Cards);
        Assert.Equal((Id(41), "alt-art"), (pick.ScryfallId, pick.ImageUriArtCrop));

        var swap = await builder.ApplySwapsAsync(deck.Id, deck.UserId,
            new AiApplySwapsRequest { PriceRange = "budget", Swaps = [new CardSwapDto { Out = "Old Rock", In = "Mind Stone" }] });
        Assert.Single(swap.Swaps);
        Assert.Equal(Id(41), (await Get<MtgEngineDbContext>().CollectionCards.AsNoTracking().SingleAsync()).ScryfallId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cheap_gold_copy_cannot_put_a_card_in_the_budget_pool(bool hasExpensiveCopy)
    {
        _editions = [Edition(41, "gld", "2026-01-01", "1", special: "gold")];
        await LoadAsync(Card(4, "Mind Stone", art: hasExpensiveCopy, usd: "9"), Card(3, "Sol Ring", usd: "2"));
        var pool = await Get<BulkDataService>().GetLegalCardsByRoleAsync(new HashSet<MtgEngine.Domain.Enums.ManaColor>(), 3, 3m);
        var names = pool.Values.SelectMany(group => group).ToArray();
        Assert.Contains("Sol Ring", names);
        Assert.DoesNotContain("Mind Stone", names);
    }

    [Theory]
    [InlineData("budget", 40)]
    [InlineData("any", 41)]
    public async Task Applying_an_old_plan_rechecks_a_gold_pin_only_when_a_budget_applies(string range, int expected)
    {
        _editions = [Edition(40, "reg", "2025-01-01", "2"), Edition(41, "gld", "2026-01-01", "1", special: "gold")];
        var deck = await DeckAsync(localPrinting: false);
        await Get<IAiBuildService>().ApplyPlanAsync(deck.Id, deck.UserId, new AiApplyPlanRequest
        {
            CommanderOracleId = Oracle(1),
            PriceRange = range,
            Cards = [new PlannedCardDto { OracleId = Oracle(4), ScryfallId = Id(41), Board = "main" }],
        });

        var row = await Get<MtgEngineDbContext>().CollectionCards.AsNoTracking().SingleAsync(c => c.OracleId == Oracle(4));
        Assert.Equal(Id(expected), row.ScryfallId);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(6)]
    public async Task Suggestions_and_mana_tuning_show_every_field_of_the_offered_printing_on_a_live_lookup(int oracle)
    {
        await LoadAsync(Card(4, "Mind Stone", art: false, text: "Draw a card.", usd: "9"), Card(6, "Urza's Mine", "Land", art: false));
        _site.Editions[oracle] =
        [
            Edition(41, "prm", "2026-01-01", "1", oracle, "promo"),
            Edition(40, "reg", "2025-01-01", "2", oracle),
        ];

        string? id;
        CardDto? card;
        if (oracle == 4)
        {
            var picks = await Get<IDeckSuggestionsService>().GetSuggestionsAsync(new DeckSuggestionsRequest { CommanderOracleId = Oracle(1) });
            var pick = Assert.Single(picks.LatestSet.Concat(picks.TopSynergy));
            (id, card) = (pick.ScryfallId, pick.Card);
        }
        else
        {
            var advice = await Get<IManaFineTuneService>().GetFineTuneAsync(new ManaFineTuneRequest());
            var pick = Assert.Single(advice.LandSuggestions);
            (id, card) = (pick.ScryfallId, pick.Card);
        }
        Assert.Equal(Id(40), id);
        Assert.NotNull(card);
        Assert.Equal(("reg", "40", "reg-artist", "reg-rarity"), (card.SetCode, card.CollectorNumber, card.Artist, card.Rarity));
        Assert.Equal(("reg-front", "reg-small", "reg-art"), (card.ImageUriNormal, card.ImageUriSmall, card.ImageUriArtCrop));
        Assert.Equal(2m, card.Prices?.Usd);
    }

    [Fact]
    public async Task A_scanned_set_and_number_keep_the_matching_promo_over_the_sets_default()
    {
        _editions = [Edition(2, "test", "2025-01-01", "2"), Edition(3, "test", "2025-01-01", "1", special: "promo")];
        await LoadAsync(Card(4, "Mind Stone", art: false));
        _model.Scan = "Mind Stone";
        var scan = await Get<CardVisionService>().IdentifyCardAsync(TestImages.ScanFrame, default);
        Assert.Equal((Id(3), "test", "3"), (scan.ScryfallId, scan.SetCode, scan.CollectorNumber));
    }

    [Fact]
    public async Task A_scan_with_no_matching_set_or_number_uses_the_usual_image_without_the_guessed_number()
    {
        _editions = [Edition(40, "reg", "2025-01-01", "2"), Edition(41, "prm", "2026-01-01", "1", special: "promo")];
        await LoadAsync(Card(4, "Mind Stone", art: false));
        _model.Scan = "Mind Stone"; // The model says Test #3, neither of which exists for this card.
        var scan = await Get<CardVisionService>().IdentifyCardAsync(TestImages.ScanFrame, default);
        Assert.Equal(Id(40), scan.ScryfallId);
        Assert.Null(scan.CollectorNumber);
        Assert.Null(scan.SetName);
        Assert.Null(scan.SetCode);
    }

    public void Dispose()
    {
        _scope.Dispose();
        _host.Dispose();
        _api.Dispose();
        Directory.Delete(_dir, recursive: true);
    }
}
