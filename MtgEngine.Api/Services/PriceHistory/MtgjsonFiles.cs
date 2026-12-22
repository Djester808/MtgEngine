using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Options;

namespace MtgEngine.Api.Services.PriceHistory;

/// <summary>
/// The two MTGJSON files the price backfill reads (#765), kept on disk as downloaded: every
/// printing's daily prices for the last 90 days, and the table that maps MTGJSON's card ids to
/// Scryfall's. A file is replaced only by a complete newer one, so a failed download leaves the
/// last good copy in place.
/// </summary>
public sealed class MtgjsonFiles
{
    internal const string Prices = "AllPrices.json.gz";
    internal const string Identifiers = "csv/cardIdentifiers.csv.gz";

    private const int BufferBytes = 1 << 16;

    private readonly HttpClient _http;
    private readonly long _maxBytes;

    public MtgjsonFiles(HttpClient http, IOptions<PriceBackfillOptions> options)
    {
        _http = http;
        _maxBytes = options.Value.MaxDownloadMegabytes * 1024L * 1024L;
        Folder = options.Value.Directory is { Length: > 0 } configured
            ? configured
            : Path.Combine(AppContext.BaseDirectory, "price-history");
    }

    /// <summary>The folder the files and the backfill's own progress are kept in.</summary>
    internal string Folder { get; }

    /// <summary>Identifies the price file on disk; null when there is none.</summary>
    internal string? PricesTag => Tag(Prices);

    /// <summary>
    /// Brings both files up to date. Each request names the copy on disk, so an unchanged file
    /// costs one 304 and no download.
    /// </summary>
    internal async Task RefreshAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Folder);
        // The id table first: a new price file must never be read with an id table older than it.
        await RefreshAsync(Identifiers, ct).ConfigureAwait(false);
        await RefreshAsync(Prices, ct).ConfigureAwait(false);
    }

    /// <summary>The file's contents, decompressed as they are read.</summary>
    internal Stream Open(string name) =>
        new GZipStream(OnDisk(LocalPath(name), FileMode.Open, FileAccess.Read, FileShare.Read), CompressionMode.Decompress);

    private async Task RefreshAsync(string name, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, name);
        if (Tag(name) is { } tag)
            request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Parse(tag));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotModified)
            return;
        response.EnsureSuccessStatusCode();
        var newTag = response.Headers.ETag?.ToString()
            ?? throw new InvalidDataException($"{name} came without an ETag, so an unchanged copy could not be told apart.");

        var path = LocalPath(name);
        var partial = path + ".part";
        try
        {
            var target = OnDisk(partial, FileMode.Create, FileAccess.Write, FileShare.None);
            await using (target.ConfigureAwait(false))
            {
                var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using (source.ConfigureAwait(false))
                    await CopyAsync(source, target, name, ct).ConfigureAwait(false);
            }
            // The tag goes first and comes back last: a crash in between costs a repeat download,
            // never a new file under an old tag.
            File.Delete(TagPath(name));
            File.Move(partial, path, overwrite: true);
            await File.WriteAllTextAsync(TagPath(name), newTag, ct).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(partial);
        }
    }

    private async Task CopyAsync(Stream source, Stream target, string name, CancellationToken ct)
    {
        var buffer = new byte[BufferBytes];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > _maxBytes)
                throw new InvalidDataException($"{name} is larger than the {_maxBytes} byte limit.");
            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
    }

    private static FileStream OnDisk(string path, FileMode mode, FileAccess access, FileShare share) =>
        // mutation-gate equivalent `false`: asynchronous file access changes how a thread waits, not what is read or written
        new(path, mode, access, share, BufferBytes, useAsync: true);

    private string? Tag(string name) =>
        File.Exists(LocalPath(name)) && File.Exists(TagPath(name)) ? File.ReadAllText(TagPath(name)) : null;

    private string LocalPath(string name) => Path.Combine(Folder, Path.GetFileName(name));

    private string TagPath(string name) => LocalPath(name) + ".etag";
}
