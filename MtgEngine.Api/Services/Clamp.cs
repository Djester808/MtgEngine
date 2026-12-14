namespace MtgEngine.Api.Services;

/// <summary>THROWAWAY for #172: proves the mutation gate. Keeps a value inside a range.</summary>
public static class Clamp
{
    /// <summary>The value, raised to <paramref name="min"/> or lowered to <paramref name="max"/>.</summary>
    public static int Within(int value, int min, int max)
    {
        // mutation-gate equivalent `value <= min`: value == min returns min either way
        if (value < min)
            return min;

        // mutation-gate equivalent `value >= max`: value == max returns max either way
        if (value > max)
            return max;

        return value;
    }
}
