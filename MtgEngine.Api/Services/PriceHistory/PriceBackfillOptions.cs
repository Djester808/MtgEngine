namespace MtgEngine.Api.Services.PriceHistory;

/// <summary>Where past prices come from and how much the backfill may download (#765).</summary>
public sealed class PriceBackfillOptions
{
    public const string SectionName = "PriceBackfill";

    /// <summary>False turns the backfill off: nothing is downloaded and no past day is filled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The folder that serves the history files, ending in <c>/</c>.</summary>
    public string BaseUrl { get; set; } = "https://mtgjson.com/api/v5/";

    /// <summary>Where the two downloaded files are kept; empty means <c>price-history</c> in <c>Data:Directory</c>, or beside the app.</summary>
    public string Directory { get; set; } = "";

    /// <summary>A file larger than this is refused. The price file was 145 MB in December 2026.</summary>
    public int MaxDownloadMegabytes { get; set; } = 400;

    // Only the local machine (a stand-in for tests) may be read over plain http.
    internal bool IsValid() => MaxDownloadMegabytes >= 1
        && Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
        && uri.AbsoluteUri.EndsWith('/')
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));
}
