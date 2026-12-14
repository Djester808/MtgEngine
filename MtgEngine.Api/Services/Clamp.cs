namespace MtgEngine.Api.Services;

/// <summary>THROWAWAY for #172: proves the mutation gate. Keeps a value inside a range.</summary>
public static class Clamp
{
    /// <summary>The value, raised to <paramref name="min"/> or lowered to <paramref name="max"/>.</summary>
    public static int Within(int value, int min, int max)
    {
        // Stryker disable once Equality
        if (value < min)
            return min;

        // Stryker disable once Equality
        if (value > max)
            return max;

        return value;
    }
}
