using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The Retry-After arithmetic of the shared rejection writer, for the hints the built-in
/// limiters can give (fractions, zero) and the case where they give none.
/// </summary>
public sealed class RateLimitRejectionTests
{
    private sealed class Lease(TimeSpan? retryAfter) : RateLimitLease
    {
        public override bool IsAcquired => false;
        public override IEnumerable<string> MetadataNames => retryAfter is null ? [] : [MetadataName.RetryAfter.Name];
        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = metadataName == MetadataName.RetryAfter.Name ? retryAfter : null;
            return metadata is not null;
        }
    }

    private static async Task<(string RetryAfter, int Status, string? Detail)> RejectAsync(TimeSpan? hint)
    {
        var services = new ServiceCollection().AddLogging().AddProblemDetails().BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Response.Body = new MemoryStream();

        await RateLimitRejection.WriteAsync(new OnRejectedContext { HttpContext = http, Lease = new Lease(hint) }, CancellationToken.None);

        http.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(http.Response.Body);
        return (http.Response.Headers.RetryAfter.ToString(), http.Response.StatusCode, doc.RootElement.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task A_fractional_hint_rounds_up_to_whole_seconds()
    {
        var (retryAfter, status, detail) = await RejectAsync(TimeSpan.FromSeconds(9.2));
        Assert.Equal("10", retryAfter);
        Assert.Equal(StatusCodes.Status429TooManyRequests, status);
        Assert.Equal("Too many requests. Try again in 10 s.", detail);
    }

    [Fact]
    public async Task A_zero_hint_still_asks_for_one_second()
    {
        Assert.Equal("1", (await RejectAsync(TimeSpan.Zero)).RetryAfter);
    }

    [Fact]
    public async Task No_hint_falls_back_to_the_longest_window()
    {
        Assert.Equal("60", (await RejectAsync(null)).RetryAfter);
    }
}
