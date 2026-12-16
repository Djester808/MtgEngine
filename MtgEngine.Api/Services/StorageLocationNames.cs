using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>How two location names compare. The unique index on (user, name) uses SQLite NOCASE, which
/// folds the letters A to Z only, so every in-memory match uses the same rule; a Unicode fold would
/// merge names the database keeps apart.</summary>
public sealed class StorageLocationNames : IEqualityComparer<string>, IComparer<string?>
{
    public static readonly StorageLocationNames Comparer = new();

    /// <summary>What a user sees when the list is full.</summary>
    public static string CapDetail => $"You can keep up to {StorageLocation.MaxPerUser} storage locations.";

    public bool Equals(string? x, string? y) => Compare(x, y) == 0;

    // Match SQLite NOCASE, keeping rows without a location last on the collection page.
    public int Compare(string? x, string? y)
    {
        if (x is null)
            return y is null ? 0 : 1;
        if (y is null)
            return -1;
        for (var i = 0; i < Math.Min(x.Length, y.Length); i++)
        {
            var order = Fold(x[i]).CompareTo(Fold(y[i]));
            if (order != 0)
                return order;
        }
        return x.Length.CompareTo(y.Length);
    }

    public int GetHashCode(string value)
    {
        var hash = new HashCode();
        foreach (var c in value)
            hash.Add(Fold(c));
        return hash.ToHashCode();
    }

    private static char Fold(char c) => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;
}
