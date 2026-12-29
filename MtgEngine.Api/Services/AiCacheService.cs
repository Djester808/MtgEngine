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
    /// <paramref name="ct"/> cancels the cache read and write; the factory closes over its
    /// own token. A request cancelled before its write stores nothing.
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
    private readonly TimeProvider _clock;

    /// <summary>Entries older than this are treated as misses and refreshed.</summary>
    /// <remarks>
    /// A short-lived entry is stored aged against this, so a change here moves when the stored
    /// ones end: raise the suggestions cache version with it.
    /// </remarks>
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromDays(14);

    public AiCacheService(MtgEngineDbContext db, ILogger<AiCacheService> logger, TimeProvider? clock = null)
    {
        _db = db;
        _logger = logger;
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
        var cutoff = _clock.GetUtcNow().UtcDateTime - fullTtl;

        var hit = await _db.AiResponseCache.FirstOrDefaultAsync(c =>
            c.Kind == kind && c.CacheKey == key && c.ModelVersion == modelVersion, ct);

        if (hit is not null && hit.CreatedAt >= cutoff)
        {
            try
            {
                var cached = JsonSerializer.Deserialize<T>(hit.PayloadJson, AnthropicResponse.JsonOptions);
                if (cached is not null)
                {
                    _logger.LogDebug("AI cache hit: {Kind} {Key}", kind, key[..8]);
                    return cached;
                }
            }
            catch (JsonException ex)
            {
                // Payload shape changed since it was written -- fall through and refresh.
                _logger.LogWarning(ex, "Discarding unreadable AI cache entry {Kind} {Key}", kind, key[..8]);
            }
        }

        var fresh = await factory();
        if (fresh is IConditionalCacheEntry { Cacheable: false })
            return fresh;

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

        return fresh;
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
