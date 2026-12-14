using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Anthropic:BaseUrl decides who receives the API key, so a bad value stops the app at boot
/// instead of turning every AI call into a 500 (MtgEngine#75 review).
/// </summary>
public sealed class AnthropicEndpointTests
{
    private static Uri Read(string? value) =>
        AnthropicEndpoint.BaseUrl(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [AnthropicEndpoint.BaseUrlPath] = value })
            .Build());

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Unset_is_the_paid_service(string? value) =>
        Assert.Equal(new Uri("https://api.anthropic.com/"), Read(value));

    [Theory]
    [InlineData("not a url")]
    [InlineData("/v1/")]
    [InlineData("ftp://localhost/")]
    public void A_value_that_is_not_an_absolute_http_url_stops_the_app(string value)
    {
        var ex = Assert.Throws<ConfigurationException>(() => Read(value));
        Assert.Contains("Anthropic:BaseUrl must be an absolute http(s) URL", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://api.anthropic.com/")]
    [InlineData("http://10.0.0.5:8080/")]
    public void Plain_http_to_another_machine_stops_the_app(string value)
    {
        var ex = Assert.Throws<ConfigurationException>(() => Read(value));
        Assert.Contains("uses http", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://localhost:7395/", "http://localhost:7395/")]
    [InlineData("http://127.0.0.1:7395", "http://127.0.0.1:7395/")]
    [InlineData("http://[::1]:7395/", "http://[::1]:7395/")]
    public void Plain_http_to_a_local_stand_in_is_allowed(string value, string expected) =>
        Assert.Equal(expected, Read(value).AbsoluteUri);

    [Theory]
    [InlineData("not a url")]
    [InlineData("http://api.anthropic.com/")]
    public void The_app_does_not_start_with_a_bad_base_url(string value)
    {
        using var factory = new ApiFactory(("Anthropic:BaseUrl", value));

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains(Chain(ex), e => e is ConfigurationException);
    }

    [Theory]
    [InlineData(null, "https://api.anthropic.com/")]
    [InlineData("http://localhost:7395", "http://localhost:7395/")]
    public void The_app_sends_ai_requests_to_the_checked_base_url(string? value, string expected)
    {
        using var factory = value is null ? new ApiFactory() : new ApiFactory(("Anthropic:BaseUrl", value));
        factory.CreateClient().Dispose();

        var http = factory.Services.GetRequiredService<IHttpClientFactory>().CreateClient("AnthropicApi");
        Assert.Equal(expected, http.BaseAddress?.AbsoluteUri);
    }

    private static IEnumerable<Exception> Chain(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
            yield return e;
    }

    [Theory]
    [InlineData("https://proxy.example.test/anthropic", "https://proxy.example.test/anthropic/")]
    [InlineData(" https://api.anthropic.com/ ", "https://api.anthropic.com/")]
    public void A_path_gets_its_trailing_slash_so_request_paths_append(string value, string expected)
    {
        var uri = Read(value);
        Assert.Equal(expected, uri.AbsoluteUri);
        // Without the slash, "v1/messages" would replace the last segment instead of appending.
        Assert.Equal(expected + "v1/messages", new Uri(uri, "v1/messages").AbsoluteUri);
    }
}
