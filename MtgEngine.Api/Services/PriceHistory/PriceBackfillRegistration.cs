using Microsoft.Extensions.Options;

namespace MtgEngine.Api.Services.PriceHistory;

public static class PriceBackfillRegistration
{
    /// <summary>The price backfill, its download client and its settings; a bad setting stops startup.</summary>
    public static IServiceCollection AddPriceBackfill(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<PriceBackfillOptions>()
            .Bind(configuration.GetSection(PriceBackfillOptions.SectionName))
            .PostConfigure(o => o.Directory = DataLocations.PriceHistory(configuration))
            .Validate(o => o.IsValid(), "PriceBackfill:BaseUrl must be an absolute https URL ending in /, and PriceBackfill:MaxDownloadMegabytes at least 1.")
            .ValidateOnStart();
        services.AddHttpClient<MtgjsonFiles>((provider, client) =>
        {
            client.BaseAddress = new Uri(provider.GetRequiredService<IOptions<PriceBackfillOptions>>().Value.BaseUrl);
            client.DefaultRequestHeaders.Add("User-Agent", "PriceHistoryClient/1.0");
        });
        services.AddScoped<PriceGaps>();
        services.AddScoped<PriceHistoryImport>();
        services.AddScoped<CollectionValueBackfill>();
        services.AddHostedService<PriceBackfillWorker>();
        return services;
    }
}
