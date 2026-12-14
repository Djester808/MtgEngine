using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

public class ClampTests
{
    [Theory]
    [InlineData(-3, 0, 10, 0)]
    [InlineData(14, 0, 10, 10)]
    [InlineData(5, 0, 10, 5)]
    [InlineData(0, 0, 10, 0)]
    [InlineData(10, 0, 10, 10)]
    [InlineData(3, 3, 8, 3)]
    [InlineData(8, 3, 8, 8)]
    public void Keeps_the_value_inside_the_range_edges_included(int value, int min, int max, int expected)
    {
        Assert.Equal(expected, Clamp.Within(value, min, max));
    }
}
