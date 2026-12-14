using System.Data.Common;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;
using static MtgEngine.Api.Tests.CancellationTests;

namespace MtgEngine.Api.Tests;

/// <summary>
/// A client that leaves a collection, deck, forum or commander-stats request stops its
/// database work (#68). The interceptor holds one SQL command until the token EF was given
/// fires, so an action or service that drops the request token leaves the command running
/// and the test times out instead of passing. Writes are then read back: nothing was stored.
/// </summary>
public sealed class DatabaseCancellationTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private const string HeldHeader = "X-Held-Request";
    private const string Commander = "00037840-6089-42ec-8c5c-281f9f474504";

    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        for (var i = _owned.Count - 1; i >= 0; i--)
            _owned[i].Dispose();
    }

    /// <summary>Holds the first command, once armed, whose SQL contains <see cref="Sql"/>.</summary>
    private sealed class HeldCommand : DbCommandInterceptor
    {
        private int _armed;
        public string Sql { get; private set; } = "";
        public Hold Hold { get; } = new();

        public void Arm(string sql)
        {
            Sql = sql;
            Volatile.Write(ref _armed, 1);
        }

        private async Task HoldIfMatchedAsync(DbCommand command, CancellationToken ct)
        {
            if (command.CommandText.Contains(Sql, StringComparison.Ordinal) && Interlocked.Exchange(ref _armed, 0) == 1)
                await Hold.OpenAsync(0, ct);
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await HoldIfMatchedAsync(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await HoldIfMatchedAsync(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            await HoldIfMatchedAsync(command, cancellationToken);
            return result;
        }
    }

    /// <summary>A signed-in client of a test host whose database commands pass through a <see cref="HeldCommand"/>.</summary>
    private sealed record Host(WebApplicationFactory<Program> App, HttpClient Http, string Token, TaskCompletionSource Finished)
    {
        /// <summary>Sends the request under test, leaves once its command is held, and waits for the server to finish.</summary>
        public async Task LeaveWhileHeldAsync(HeldCommand held, string sql, HttpRequestMessage request)
        {
            request.Headers.Add(HeldHeader, "1");
            request.Headers.Authorization = new("Bearer", Token);
            using var leave = new CancellationTokenSource();
            held.Arm(sql);

            var call = Http.SendAsync(request, leave.Token);
            await held.Hold.CancelWhileHeldAsync(leave);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
            await Finished.Task.WaitAsync(Patience);
        }

        public async Task<T> ReadAsync<T>(Func<MtgEngineDbContext, Task<T>> read)
        {
            using var scope = App.Services.CreateScope();
            return await read(scope.ServiceProvider.GetRequiredService<MtgEngineDbContext>());
        }

        public async Task<Guid> CreateAsync(string path, object body)
        {
            var response = await Http.SendAsync(ApiFactory.Post(path, body, Token));
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.GetProperty("id").GetGuid();
        }

        /// <summary>A deck holding one copy of one card; returns the deck and the card row.</summary>
        public Task<(Guid Holder, Guid Card)> DeckWithOneCardAsync() =>
            WithOneCardAsync("/api/decks", new { name = "Atraxa", format = "commander" });

        /// <summary>A collection holding one copy of one card; returns the collection and the card row.</summary>
        public Task<(Guid Holder, Guid Card)> CollectionWithOneCardAsync() =>
            WithOneCardAsync("/api/collections", new { name = "Binder" });

        private async Task<(Guid Holder, Guid Card)> WithOneCardAsync(string path, object body)
        {
            var holder = await CreateAsync(path, body);
            var card = new CollectionCard(holder, Commander, null, 1, 0, null, "main");
            await ReadAsync(async db =>
            {
                db.CollectionCards.Add(card);
                return await db.SaveChangesAsync();
            });
            return (holder, card.Id);
        }

        /// <summary>How many collections and decks are hidden (soft-deleted).</summary>
        public Task<int> HiddenAsync() =>
            ReadAsync(db => db.Collections.IgnoreQueryFilters().CountAsync(c => c.DeletedAt != null));

        /// <summary>A published deck with one comment on it; returns the post and the comment.</summary>
        public async Task<(Guid Post, Guid Comment)> PostWithOneCommentAsync()
        {
            var deck = await CreateAsync("/api/decks", new { name = "Atraxa", format = "commander" });
            var post = await CreateAsync("/api/forum", new { deckId = deck });
            var comment = await CreateAsync($"/api/forum/{post}/comments", new { content = "Nice list" });
            return (post, comment);
        }
    }

    private async Task<Host> StartAsync(HeldCommand held)
    {
        var api = new ApiFactory();
        _owned.Add(api);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var app = api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.ConfigureDbContext<MtgEngineDbContext>(o => o.AddInterceptors(held));
            // Card details answer at once, so no request waits on a catalogue that never loads.
            services.RemoveAll<ICardLookup>();
            services.AddSingleton<ICardLookup>(new AiFakes.Cards());
            services.AddSingleton<IStartupFilter>(new SignalWhenHeldRequestEnds(finished));
        }));
        _owned.Add(app);
        var http = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await api.AddUserAsync("Jace");
        var login = await http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "jace", password = ApiFactory.Password }));
        using var body = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        return new Host(app, http, body.RootElement.GetProperty("token").GetString()!, finished);
    }

    /// <summary>Completes once the request under test has left the whole pipeline, error handling included.</summary>
    private sealed class SignalWhenHeldRequestEnds(TaskCompletionSource finished) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, call) =>
            {
                try
                {
                    await call();
                }
                finally
                {
                    if (context.Request.Headers.ContainsKey(HeldHeader))
                        finished.TrySetResult();
                }
            });
            next(app);
        };
    }

    // ---- Reads: the query itself is cancelled ----

    [Theory]
    [InlineData("/api/collections", "FROM \"Collections\"")]
    [InlineData("/api/collections/9f1c2a77-58a4-4a3c-9b0e-2f6d4b1c8e01", "FROM \"Collections\"")]
    [InlineData("/api/decks", "FROM \"Collections\"")]
    [InlineData("/api/decks/9f1c2a77-58a4-4a3c-9b0e-2f6d4b1c8e01", "FROM \"Collections\"")]
    [InlineData("/api/commanders", "FROM \"ForumPosts\"")]
    [InlineData("/api/commanders/" + Commander + "/cards", "FROM \"ForumPosts\"")]
    [InlineData("/api/commanders/" + Commander + "/history", "FROM \"ForumPosts\"")]
    [InlineData("/api/commanders/" + Commander + "/similar", "FROM \"ForumPosts\"")]
    [InlineData("/api/commanders/" + Commander + "/decks", "FROM \"ForumPosts\"")]
    public async Task A_client_that_leaves_a_read_cancels_its_query(string path, string sql)
    {
        var held = new HeldCommand();
        var host = await StartAsync(held);

        await host.LeaveWhileHeldAsync(held, sql, new HttpRequestMessage(HttpMethod.Get, path));
    }

    // ---- Writes: the insert or update is cancelled and nothing is stored ----

    [Fact]
    public async Task A_client_that_leaves_while_a_collection_is_created_stores_no_collection()
    {
        var held = new HeldCommand();
        var host = await StartAsync(held);

        await host.LeaveWhileHeldAsync(held, "INSERT INTO \"Collections\"",
            ApiFactory.Post("/api/collections", new { name = "Binder" }));

        Assert.Equal(0, await host.ReadAsync(db => db.Collections.CountAsync()));
    }

    [Fact]
    public async Task A_client_that_leaves_while_a_deck_is_created_stores_no_deck()
    {
        var held = new HeldCommand();
        var host = await StartAsync(held);

        await host.LeaveWhileHeldAsync(held, "INSERT INTO \"Collections\"",
            ApiFactory.Post("/api/decks", new { name = "Atraxa", format = "commander" }));

        Assert.Equal(0, await host.ReadAsync(db => db.Collections.CountAsync()));
    }

    [Fact]
    public async Task A_client_that_leaves_while_a_collection_is_renamed_keeps_the_old_name()
    {
        var held = new HeldCommand();
        var host = await StartAsync(held);
        var id = await host.CreateAsync("/api/collections", new { name = "Binder" });

        await host.LeaveWhileHeldAsync(held, "UPDATE \"Collections\"", new HttpRequestMessage(HttpMethod.Put, $"/api/collections/{id}")
        {
            Content = JsonContent.Create(new { name = "Trade binder" }),
        });

        Assert.Equal("Binder", await host.ReadAsync(db => db.Collections.Select(c => c.Name).SingleAsync()));
    }

    [Fact]
    public async Task A_client_that_leaves_while_a_deck_is_published_publishes_nothing()
    {
        var held = new HeldCommand();
        var host = await StartAsync(held);
        var deck = await host.CreateAsync("/api/decks", new { name = "Atraxa", format = "commander" });

        await host.LeaveWhileHeldAsync(held, "INSERT INTO \"ForumPosts\"",
            ApiFactory.Post("/api/forum", new { deckId = deck, description = "Proliferate" }));

        Assert.Equal(0, await host.ReadAsync(db => db.ForumPosts.CountAsync()));
    }

    [Fact]
    public async Task A_client_that_leaves_while_a_comment_is_posted_stores_no_comment()
    {
        var held = new HeldCommand();
        var host = await StartAsync(held);
        var deck = await host.CreateAsync("/api/decks", new { name = "Atraxa", format = "commander" });
        var post = await host.CreateAsync("/api/forum", new { deckId = deck });

        await host.LeaveWhileHeldAsync(held, "INSERT INTO \"ForumComments\"",
            ApiFactory.Post($"/api/forum/{post}/comments", new { content = "Nice list" }));

        Assert.Equal(0, await host.ReadAsync(db => db.ForumComments.CountAsync()));
    }

    [Fact]
    public async Task A_client_that_leaves_while_a_deck_card_is_updated_keeps_the_old_count()
    {
        var held = new HeldCommand();
        var host = await StartAsync(held);
        var (deck, card) = await host.DeckWithOneCardAsync();

        await host.LeaveWhileHeldAsync(held, "UPDATE \"CollectionCards\"",
            new HttpRequestMessage(HttpMethod.Put, $"/api/decks/{deck}/cards/{card}")
            {
                Content = JsonContent.Create(new { quantity = 3, quantityFoil = 0 }),
            });

        Assert.Equal(1, await host.ReadAsync(db => db.CollectionCards.Select(c => c.Quantity).SingleAsync()));
    }

    [Fact]
    public async Task A_client_that_leaves_while_a_deck_card_is_removed_keeps_the_card()
    {
        var held = new HeldCommand();
        var host = await StartAsync(held);
        var (deck, card) = await host.DeckWithOneCardAsync();

        await host.LeaveWhileHeldAsync(held, "DELETE FROM \"CollectionCards\"",
            new HttpRequestMessage(HttpMethod.Delete, $"/api/decks/{deck}/cards/{card}"));

        Assert.Equal(1, await host.ReadAsync(db => db.CollectionCards.CountAsync()));
    }

    // The four routes below run their change inside the undo runner's lambda, where CA2016
    // cannot see an omitted token; these tests are what catches one.

    [Fact]
    public async Task A_client_that_leaves_while_a_collection_is_deleted_keeps_the_collection()
    {
        var held = new HeldCommand();
        var host = await StartAsync(held);
        var (collection, _) = await host.CollectionWithOneCardAsync();

        await host.LeaveWhileHeldAsync(held, "UPDATE \"Collections\"",
            new HttpRequestMessage(HttpMethod.Delete, $"/api/collections/{collection}"));

        Assert.Equal(0, await host.HiddenAsync());
    }

    [Fact]
    public async Task A_client_that_leaves_while_a_deck_is_deleted_keeps_the_deck()
    {
        var held = new HeldCommand();
        var host = await StartAsync(held);
        var (deck, _) = await host.DeckWithOneCardAsync();

        await host.LeaveWhileHeldAsync(held, "UPDATE \"Collections\"",
            new HttpRequestMessage(HttpMethod.Delete, $"/api/decks/{deck}"));

        Assert.Equal(0, await host.HiddenAsync());
    }

    [Fact]
    public async Task A_client_that_leaves_while_a_collection_card_is_updated_keeps_the_old_count()
    {
        var held = new HeldCommand();
        var host = await StartAsync(held);
        var (collection, card) = await host.CollectionWithOneCardAsync();

        await host.LeaveWhileHeldAsync(held, "UPDATE \"CollectionCards\"",
            new HttpRequestMessage(HttpMethod.Put, $"/api/collections/{collection}/cards/{card}")
            {
                Content = JsonContent.Create(new { quantity = 3, quantityFoil = 0 }),
            });

        Assert.Equal(1, await host.ReadAsync(db => db.CollectionCards.Select(c => c.Quantity).SingleAsync()));
    }

    [Fact]
    public async Task A_client_that_leaves_while_a_collection_card_is_removed_keeps_the_card()
    {
        var held = new HeldCommand();
        var host = await StartAsync(held);
        var (collection, card) = await host.CollectionWithOneCardAsync();

        await host.LeaveWhileHeldAsync(held, "DELETE FROM \"CollectionCards\"",
            new HttpRequestMessage(HttpMethod.Delete, $"/api/collections/{collection}/cards/{card}"));

        Assert.Equal(1, await host.ReadAsync(db => db.CollectionCards.CountAsync()));
    }

    [Fact]
    public async Task A_client_that_leaves_while_a_post_is_deleted_keeps_the_post()
    {
        var held = new HeldCommand();
        var host = await StartAsync(held);
        var (post, _) = await host.PostWithOneCommentAsync();

        await host.LeaveWhileHeldAsync(held, "DELETE FROM \"ForumPosts\"",
            new HttpRequestMessage(HttpMethod.Delete, $"/api/forum/{post}"));

        Assert.Equal(1, await host.ReadAsync(db => db.ForumPosts.CountAsync()));
    }

    [Fact]
    public async Task A_client_that_leaves_while_a_comment_is_edited_keeps_the_old_text()
    {
        var held = new HeldCommand();
        var host = await StartAsync(held);
        var (post, comment) = await host.PostWithOneCommentAsync();

        await host.LeaveWhileHeldAsync(held, "UPDATE \"ForumComments\"",
            new HttpRequestMessage(HttpMethod.Put, $"/api/forum/{post}/comments/{comment}")
            {
                Content = JsonContent.Create(new { content = "Edited" }),
            });

        Assert.Equal("Nice list", await host.ReadAsync(db => db.ForumComments.Select(c => c.Content).SingleAsync()));
    }

    [Fact]
    public async Task A_client_that_leaves_while_a_comment_is_deleted_keeps_the_comment()
    {
        var held = new HeldCommand();
        var host = await StartAsync(held);
        var (post, comment) = await host.PostWithOneCommentAsync();

        await host.LeaveWhileHeldAsync(held, "DELETE FROM \"ForumComments\"",
            new HttpRequestMessage(HttpMethod.Delete, $"/api/forum/{post}/comments/{comment}"));

        Assert.Equal(1, await host.ReadAsync(db => db.ForumComments.CountAsync()));
    }
}
