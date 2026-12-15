using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>How two location names compare. The unique index on (user, name) uses SQLite NOCASE, which
/// folds the letters A to Z only, so every in-memory match uses the same rule; a Unicode fold would
/// merge names the database keeps apart.</summary>
public sealed class StorageLocationNames : IEqualityComparer<string>
{
    public static readonly StorageLocationNames Comparer = new();

    /// <summary>What a user sees when the list is full.</summary>
    public static string CapDetail => $"You can keep up to {StorageLocation.MaxPerUser} storage locations.";

    public bool Equals(string? x, string? y) =>
        x is not null && y is not null && x.Length == y.Length && Enumerable.Range(0, x.Length).All(i => Fold(x[i]) == Fold(y[i]));

    public int GetHashCode(string value)
    {
        var hash = new HashCode();
        foreach (var c in value)
            hash.Add(Fold(c));
        return hash.ToHashCode();
    }

    private static char Fold(char c) => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;
}
