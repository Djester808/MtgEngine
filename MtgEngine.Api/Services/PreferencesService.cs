using System.Text.Json;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Services;

/// <summary>A signed-in user's display preferences, stored as one JSON blob on their row.</summary>
public interface IPreferencesService
{
    /// <summary>The stored preferences, defaults when none are stored, or null for an unknown user.</summary>
    Task<UserPreferencesDto?> GetAsync(Guid userId, CancellationToken ct);

    /// <summary>Replaces the stored preferences, but keeps the stored insight views when none are
    /// sent; an empty map clears them. Null for an unknown user.</summary>
    Task<UserPreferencesDto?> ReplaceAsync(Guid userId, UserPreferencesDto preferences, CancellationToken ct);
}

public sealed class PreferencesService(MtgEngineDbContext db) : IPreferencesService
{
    public async Task<UserPreferencesDto?> GetAsync(Guid userId, CancellationToken ct)
    {
        var user = await db.Users.FindAsync([userId], ct);
        if (user is null)
            return null;
        if (string.IsNullOrEmpty(user.PreferencesJson))
            return new UserPreferencesDto();
        try
        {
            return JsonSerializer.Deserialize<UserPreferencesDto>(user.PreferencesJson) ?? new UserPreferencesDto();
        }
        catch (JsonException)
        {
            // A corrupt stored blob resets to defaults rather than 500ing forever.
            return new UserPreferencesDto();
        }
    }

    public async Task<UserPreferencesDto?> ReplaceAsync(Guid userId, UserPreferencesDto preferences, CancellationToken ct)
    {
        var user = await db.Users.FindAsync([userId], ct);
        if (user is null)
            return null;
        // A client from before #753 replaces the profile without the map: keep the views chosen elsewhere.
        if (preferences.InsightViews is null)
            preferences = preferences with { InsightViews = (await GetAsync(userId, ct))?.InsightViews };
        user.PreferencesJson = JsonSerializer.Serialize(preferences);
        await db.SaveChangesAsync(ct);
        return preferences;
    }
}
