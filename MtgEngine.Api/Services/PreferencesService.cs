using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Services;

/// <summary>A signed-in user's display preferences, stored as one JSON blob on their row.</summary>
public interface IPreferencesService
{
    /// <summary>The stored preferences, defaults when none are stored, or null for an unknown user.</summary>
    Task<UserPreferencesDto?> GetAsync(Guid userId, CancellationToken ct);

    /// <summary>Replaces the deck layout, forum and collection preferences. Other deck fields
    /// keep their saved values when omitted or null. Insights views merge by section. An omitted,
    /// null or empty map keeps all views. Returns the merged preferences or null for an unknown user.</summary>
    Task<UserPreferencesDto?> ReplaceAsync(Guid userId, UserPreferencesDto preferences, CancellationToken ct);
}

public sealed class PreferencesService(MtgEngineDbContext db) : IPreferencesService
{
    // Distinguish a missing user from an existing user with no preferences yet.
    private sealed record StoredPreferences(string? Json);

    private Task<StoredPreferences?> ReadAsync(Guid userId, CancellationToken ct) =>
        db.Users.AsNoTracking().Where(u => u.Id == userId)
            .Select(u => new StoredPreferences(u.PreferencesJson)).SingleOrDefaultAsync(ct);

    public async Task<UserPreferencesDto?> GetAsync(Guid userId, CancellationToken ct)
    {
        var stored = await ReadAsync(userId, ct);
        return stored is null ? null : Deserialize(stored.Json);
    }

    private static UserPreferencesDto Deserialize(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return new UserPreferencesDto();
        try
        {
            return JsonSerializer.Deserialize<UserPreferencesDto>(json) ?? new UserPreferencesDto();
        }
        catch (JsonException)
        {
            // A corrupt stored blob resets to defaults rather than 500ing forever.
            return new UserPreferencesDto();
        }
    }

    public async Task<UserPreferencesDto?> ReplaceAsync(Guid userId, UserPreferencesDto preferences, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var stored = await ReadAsync(userId, ct);
            if (stored is null)
                return null;

            var current = Deserialize(stored.Json);
            var views = current.InsightViews;
            if (preferences.InsightViews is { Count: > 0 } changes)
            {
                views ??= [];
                foreach (var (section, view) in changes)
                    views[section] = view;
            }

            // If another save wins, retry with its latest deck settings and Insights views.
            var merged = preferences with
            {
                DeckGroup = preferences.DeckGroup ?? current.DeckGroup,
                DeckSort = preferences.DeckSort ?? current.DeckSort,
                DeckSortDir = preferences.DeckSortDir ?? current.DeckSortDir,
                DeckDisplay = preferences.DeckDisplay ?? current.DeckDisplay,
                DeckZoom = preferences.DeckZoom ?? current.DeckZoom,
                DeckSwapMode = preferences.DeckSwapMode ?? current.DeckSwapMode,
                InsightViews = views
            };
            var json = JsonSerializer.Serialize(merged);
            var updated = await db.Users.Where(u => u.Id == userId && u.PreferencesJson == stored.Json)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.PreferencesJson, json), ct);
            if (updated == 1)
                return merged;
        }
    }
}
