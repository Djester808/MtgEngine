namespace MtgEngine.Api.Dtos;

/// <summary>Where card pictures come from: the only host a new cover address may name.</summary>
public sealed class ScryfallImageOptions
{
    public const string SectionName = "Scryfall";
    public const string DefaultHost = "cards.scryfall.io";

    public string ImageHost { get; set; } = DefaultHost;
}

/// <summary>Registers <see cref="ScryfallImageOptions"/> and refuses a bad host at start.</summary>
internal static class ScryfallImageOptionsRegistration
{
    public static IServiceCollection AddScryfallImageOptions(this IServiceCollection services)
    {
        services.AddOptions<ScryfallImageOptions>()
            .BindConfiguration(ScryfallImageOptions.SectionName)
            .Validate(
                o => Uri.CheckHostName(o.ImageHost) == UriHostNameType.Dns && !o.ImageHost.EndsWith('.'),
                "Scryfall:ImageHost must be a host name, such as cards.scryfall.io.")
            .ValidateOnStart();
        return services;
    }
}
