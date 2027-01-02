using Microsoft.Extensions.Diagnostics.HealthChecks;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Health;

/// <summary>
/// Whether the card data is there and fresh (#62). Never unhealthy: without it decks and collections
/// still open, and taking the only server away would not bring the cards back.
/// </summary>
internal sealed class CardsHealthCheck(BulkDataService cards, TimeProvider clock) : IHealthCheck
{
    /// <summary>The key of the last successful refresh in the result's data.</summary>
    public const string LastRefreshedAt = "lastRefreshedAt";

    // Scryfall publishes daily and the worker asks daily, so two days is a missed refresh.
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(48);

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var refreshed = cards.LastSuccessfulRefresh;
        var data = new Dictionary<string, object> { [LastRefreshedAt] = refreshed! };
        return Task.FromResult(Problem(refreshed) is { } problem
            ? HealthCheckResult.Degraded(problem, data: data)
            : HealthCheckResult.Healthy(data: data));
    }

    private string? Problem(DateTimeOffset? refreshed) =>
        !cards.FirstLoadEnded ? "Card data is still loading."
        : !cards.IsComplete ? "Card data is incomplete. The server tries again by itself."
        : refreshed is null ? "Card data has not been refreshed yet."
        : clock.GetUtcNow() - refreshed > MaxAge ? "Card data has not been refreshed for two days."
        : null;
}
