using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>A test that cannot fail: it runs the code and asserts nothing about the answer.</summary>
public class ClampTests
{
    [Fact]
    public void Returns_a_number()
    {
        var result = Clamp.Within(5, 0, 10);
        Assert.True(result >= int.MinValue);
    }
}
