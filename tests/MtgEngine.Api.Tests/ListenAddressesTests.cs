using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>The addresses the API listens on (#60): the development ones only when nothing else is chosen.</summary>
public sealed class ListenAddressesTests
{
    private static string[]? Defaults(string key, string? value) =>
        ListenAddresses.Defaults(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [key] = value })
            .Build());

    [Theory]
    [InlineData("unrelated", "x")]
    [InlineData("urls", "")]
    [InlineData("http_ports", " ")]
    public void With_nothing_chosen_the_development_addresses_hold(string key, string value) =>
        Assert.Equal(["https://localhost:7001", "http://localhost:5001"], Defaults(key, value) ?? []);

    [Theory]
    [InlineData("urls", "http://+:8080")]
    [InlineData("http_ports", "8080")]
    [InlineData("https_ports", "8443")]
    [InlineData("Kestrel:Endpoints:Web:Url", "http://+:8080")]
    public void Any_choice_replaces_them(string key, string value) => Assert.Null(Defaults(key, value));

    [Fact]
    public void The_app_takes_the_development_addresses_when_nothing_is_chosen()
    {
        // The test server opens no port; the addresses it is given are in the configuration.
        using var api = new ApiFactory();

        Assert.Equal("https://localhost:7001;http://localhost:5001", api.Services.GetRequiredService<IConfiguration>()["urls"]);
    }

    [Fact]
    public void The_app_listens_on_the_address_it_is_given_and_no_other()
    {
        using var api = new ApiFactory(("urls", "http://127.0.0.1:0"));
        api.UseKestrel();
        api.StartServer();

        var address = new Uri(Assert.Single(
            api.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses));

        Assert.Equal("127.0.0.1", address.Host);
        Assert.DoesNotContain(address.Port, new[] { 7001, 5001 });
    }
}
