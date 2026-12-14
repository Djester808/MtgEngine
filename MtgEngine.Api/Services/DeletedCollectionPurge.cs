using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Data;

namespace MtgEngine.Api.Services;

/// <summary>How long a deleted collection or deck is kept, hidden, before it is purged.</summary>
public sealed class DeletedCollectionOptions
{
    public const string SectionName = "DeletedCollections";

    /// <summary>Days a deleted collection, its cards and its forum discussion are kept hidden.</summary>
    public int RetentionDays { get; set; } = 30;

    internal bool IsValid() => RetentionDays >= 1;
}

/// <summary>
/// Removes collections and decks that were deleted more than <see cref="DeletedCollectionOptions.RetentionDays"/>
/// ago, with their cards, forum post and that post's comments (issue #27). Until then the
/// query filters keep them out of every read and Undo can bring them back.
/// </summary>
public sealed class DeletedCollectionPurge(MtgEngineDbContext db, TimeProvider clock, IOptions<DeletedCollectionOptions> options)
{
    /// <returns>How many collections and decks were purged.</returns>
    public async Task<int> PurgeAsync(CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow().UtcDateTime.AddDays(-options.Value.RetentionDays);
        // A null DeletedAt (a live collection) never compares <= cutoff.
        var expired = db.Collections.IgnoreQueryFilters().Where(c => c.DeletedAt <= cutoff);
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        // ForumPost.DeckId has no foreign key, so the post goes first by hand. Its comments and
        // the collection's cards go by the database's cascade.
        await db.ForumPosts.IgnoreQueryFilters().Where(p => expired.Any(c => c.Id == p.DeckId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        var purged = await expired.ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return purged;
    }
}

/// <summary>Runs <see cref="DeletedCollectionPurge"/> once an hour.</summary>
public sealed class DeletedCollectionPurgeWorker(IServiceScopeFactory scopes, TimeProvider clock, ILogger<DeletedCollectionPurgeWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<DeletedCollectionPurge>().PurgeAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Deleted collections could not be purged.");
            }
        }
    }
}
