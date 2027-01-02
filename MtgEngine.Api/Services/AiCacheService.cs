using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

public interface IAiCacheService
{
    /// <summary>
    /// Returns the cached payload for these inputs, or invokes <paramref name="factory"/>
    /// and caches the result. A cache write failure never fails the request.
    /// </summary>
    /// <remarks>
    /// <paramref name="ct"/> cancels the reads, wait and write. The factory must use the same
    /// token: cancelled by any other, it would pass its cancellation to every waiting caller.
    /// A request cancelled before its write stores nothing. Concurrent misses share the same
    /// answer object, which callers must treat as read-only.
    /// </remarks>
    Task<T> GetOrCreateAsync<T>(
        string kind,
        string modelVersion,
        IEnumerable<string?> keyParts,
        Func<Task<T>> factory,
        TimeSpan? ttl = null,
        CancellationToken ct = default);
}

/// <summary>A usable fallback may be returned to this caller but must be retried on the next request.</summary>
internal interface IConditionalCacheEntry
{
    bool Cacheable { get; }

    /// <summary>How long a stored entry is served; null for the cache's full time.</summary>
    TimeSpan? Lifetime => null;
}

public sealed class AiCacheService : IAiCacheService
{
    private readonly MtgEngineDbContext _db;
    private readonly ILogger<AiCacheService> _logger;
    private readonly AiCacheFlights _flights;
    private readonly TimeProvider _clock;

    /// <summary>Entries older than this are treated as misses and refreshed.</summary>
    /// <remarks>
    /// A short-lived entry is stored aged against this, so a change here moves when the stored
    /// ones end: raise the suggestions cache version with it.
    /// </remarks>
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromDays(14);

    public AiCacheService(
        MtgEngineDbContext db,
        ILogger<AiCacheService> logger,
        AiCacheFlights flights,
        TimeProvider? clock = null)
    {
        _db = db;
        _logger = logger;
        _flights = flights;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<T> GetOrCreateAsync<T>(
        string kind,
        string modelVersion,
        IEnumerable<string?> keyParts,
        Func<Task<T>> factory,
        TimeSpan? ttl = null,
        CancellationToken ct = default)
    {
        var key = ComputeKey(keyParts);
        var fullTtl = ttl ?? DefaultTtl;
        var query = _db.AiResponseCache.Where(c =>
            c.Kind == kind && c.CacheKey == key && c.ModelVersion == modelVersion);

        // Tracking an expired row here would hide a refresh committed before the second read.
        var initial = await query.AsNoTracking().FirstOrDefaultAsync(ct);
        if (TryRead<T>(initial, fullTtl, out var cached, logUnreadable: false))
            return cached;

        return await _flights.RunAsync(kind, modelVersion, key, RefreshAsync, ct);

        async Task<T> RefreshAsync()
        {
            // Another flight may have finished between our miss and joining this one.
            var hit = await query.FirstOrDefaultAsync(ct);
            if (TryRead<T>(hit, fullTtl, out var winner, logUnreadable: true))
                return winner;

            // The factory is the paid step: a caller that has just left must not start it.
            ct.ThrowIfCancellationRequested();
            var fresh = await factory();
            if (fresh is not IConditionalCacheEntry { Cacheable: false })
                await StoreAsync(hit, kind, modelVersion, key, fullTtl, fresh, ct);
            return fresh;
        }
    }

    private bool TryRead<T>(
        AiResponseCache? hit,
        TimeSpan ttl,
        [NotNullWhen(true)] out T? cached,
        bool logUnreadable)
    {
        cached = default;
        if (hit is null || hit.CreatedAt < _clock.GetUtcNow().UtcDateTime - ttl)
            return false;

        try
        {
            cached = JsonSerializer.Deserialize<T>(ScryfallPictures.Current(hit.PayloadJson), AnthropicResponse.JsonOptions);
            if (cached is null)
                return false;
            _logger.LogDebug("AI cache hit: {Kind} {Key}", hit.Kind, hit.CacheKey[..8]);
            return true;
        }
        catch (JsonException ex)
        {
            // Payload shape changed since it was written -- fall through and refresh.
            // Only the owner discards the row. Waiters may all have read the same bad payload.
            if (logUnreadable)
                _logger.LogWarning(ex, "Discarding unreadable AI cache entry {Kind} {Key}", hit.Kind, hit.CacheKey[..8]);
            return false;
        }
    }

    private async Task StoreAsync<T>(
        AiResponseCache? hit,
        string kind,
        string modelVersion,
        string key,
        TimeSpan fullTtl,
        T fresh,
        CancellationToken ct)
    {
        AiResponseCache? pending = hit;
        try
        {
            var payload = JsonSerializer.Serialize(fresh, AnthropicResponse.JsonOptions);
            // A short-lived entry is stored already aged, so that the read above and the cleanup
            // worker, which both go by CreatedAt, need no second expiry column.
            var createdAt = _clock.GetUtcNow().UtcDateTime;
            if (fresh is IConditionalCacheEntry { Lifetime: { } lifetime })
                createdAt -= fullTtl - lifetime;
            if (hit is not null)
            {
                hit.PayloadJson = payload;
                hit.CreatedAt = createdAt;
            }
            else
            {
                pending = new AiResponseCache
                {
                    Kind = kind,
                    CacheKey = key,
                    PayloadJson = payload,
                    ModelVersion = modelVersion,
                    CreatedAt = createdAt,
                };
                _db.AiResponseCache.Add(pending);
            }
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            if (pending is not null)
                _db.Entry(pending).State = EntityState.Detached;
            // A caller that has left is not owed an answer: stop, as it asked.
            if (ct.IsCancellationRequested)
                throw;
            // Caching is an optimisation; never fail the caller because we could not store.
            _logger.LogWarning(ex, "Failed to cache AI response for {Kind}", kind);
        }
    }

    /// <summary>
    /// SHA-256 over the key parts, newline-delimited so parts cannot run together
    /// (["ab","c"] must not collide with ["a","bc"]).
    /// </summary>
    private static string ComputeKey(IEnumerable<string?> parts)
    {
        var joined = string.Join('\n', parts.Select(p => p ?? string.Empty));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(joined)));
    }
}
