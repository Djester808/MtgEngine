using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Controllers;
using static MtgEngine.Api.Tests.AiRequestLimitsEndpointTests;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The global request body limit (#67): 2 MB on every endpoint, with the card scanner held to
/// one downscaled camera frame (#125) and the CSP report sink lowered to 16 KB (#226). Past a limit the answer is a 413 ProblemDetails, not a bare 500.
/// </summary>
/// <remarks>
/// The test server ignores Kestrel's limits, so this host runs on real Kestrel, on a free
/// loopback port (the appsettings endpoints are pointed away from 7001 and 5001). Bodies are
/// padded with JSON whitespace to an exact byte count. The numbers are literals on purpose:
/// 2,097,152 is the configured <c>Kestrel:Limits:MaxRequestBodySize</c> and 1,414,488 is
/// <c>IdentifyCardRequest.MaxBodyBytes</c>.
/// <para>
/// Every body is sent with <c>Expect: 100-continue</c>, as an HTTP client should for a large
/// upload. Kestrel answers an oversized Content-Length with the 413 on its first read, without
/// reading the body, and then closes the connection. A client still streaming megabytes at that
/// moment sees the connection reset before it reads the 413 (CI on #233; the local runs did not).
/// With the header the client waits for 100 Continue or the final answer before it uploads. The
/// wait is 30 seconds, not the 1-second default, so a slow runner cannot start the upload early
/// and bring the race back.
/// </para>
/// </remarks>
public sealed class RequestBodyLimitTests : IDisposable
{
    private readonly ApiFactory _api = new(
        ("Kestrel:Endpoints:Https:Url", "http://127.0.0.1:0"),
        ("Kestrel:Endpoints:Http:Url", "http://127.0.0.1:0"));
    private readonly HttpClient _http;

    public RequestBodyLimitTests()
    {
        _api.UseKestrel();
        _api.StartServer();
        _http = new HttpClient(new SocketsHttpHandler { Expect100ContinueTimeout = TimeSpan.FromSeconds(30), AllowAutoRedirect = false })
        {
            // The port Kestrel picked.
            BaseAddress = new Uri(_api.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First()),
            Timeout = TimeSpan.FromSeconds(60),
        };
    }

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
    }

    private sealed record TokenBody(string Token);

    private async Task<string> TokenAsync()
    {
        await _api.AddUserAsync("Body");
        var response = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "Body", password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<TokenBody>())!.Token;
    }

    /// <summary><paramref name="json"/> followed by spaces, <paramref name="bytes"/> bytes in all.</summary>
    private static byte[] Padded(string json, int bytes)
    {
        var body = Encoding.UTF8.GetBytes(json);
        Assert.True(body.Length <= bytes);
        return [.. body, .. Enumerable.Repeat((byte)' ', bytes - body.Length)];
    }

    private async Task<HttpResponseMessage> PostAsync(string? token, string path, byte[] body, string mediaType = "application/json")
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.ExpectContinue = true;
        return await _http.SendAsync(request);
    }

    private static async Task AssertTooLargeAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(413, problem.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("Request too large", problem.RootElement.GetProperty("title").GetString());
        Assert.Equal("The request body is too large.", problem.RootElement.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task A_body_of_2_MB_is_read_and_one_byte_more_is_a_413()
    {
        var token = await TokenAsync();
        var created = await PostAsync(token, "/api/collections", Encoding.UTF8.GetBytes("""{"name":"Body"}"""));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var rows = $"/api/collections/{JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()}/rows";

        var atLimit = await PostAsync(token, rows, Padded("[]", 2_097_152));
        var pastLimit = await PostAsync(token, rows, Padded("[]", 2_097_153));

        Assert.Equal(HttpStatusCode.OK, atLimit.StatusCode);
        await AssertTooLargeAsync(pastLimit);
    }

    [Fact]
    public async Task The_card_scanner_takes_a_body_up_to_its_own_limit_below_2_MB()
    {
        var token = await TokenAsync();
        var frame = JsonSerializer.Serialize(new { imageBase64 = TestImages.ScanFrame });

        var atLimit = await PostAsync(token, "/api/vision/identify-card", Padded(frame, 1_414_488));
        var pastLimit = await PostAsync(token, "/api/vision/identify-card", Padded(frame, 1_414_489));

        // Past validation and the frame check to the (stand-in) vision model.
        Assert.Equal(HttpStatusCode.NotFound, atLimit.StatusCode);
        Assert.Contains(ReachedService.Detail, await atLimit.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        await AssertTooLargeAsync(pastLimit);
    }

    [Fact]
    public async Task A_csp_report_of_16_KB_is_logged_and_one_byte_more_is_a_413_with_the_headers()
    {
        // 16,384 is the [RequestSizeLimit] on CspReportsController.Report. The sink is anonymous:
        // a browser posts the report without the page's token.
        const string report = """
            {"csp-report":{
              "document-uri":"https://app.example/deck/1",
              "effective-directive":"img-src",
              "blocked-uri":"https://evil.example/x.png",
              "source-file":"https://app.example/main.js",
              "line-number":12}}
            """;

        var atLimit = await PostAsync(null, "/api/csp-reports", Padded(report, 16_384), CspReportsController.MediaType);
        var pastLimit = await PostAsync(null, "/api/csp-reports", Padded(report, 16_385), CspReportsController.MediaType);

        Assert.Equal(HttpStatusCode.NoContent, atLimit.StatusCode);
        await AssertTooLargeAsync(pastLimit);
        SecurityHeadersTests.AssertBaseHeaders(pastLimit);
        Assert.Equal("default-src 'none'; frame-ancestors 'none'", SecurityHeadersTests.Single(pastLimit, "Content-Security-Policy"));
    }

    /// <summary>A multipart upload of one CSV file of <paramref name="bytes"/> bytes: a header row, then blank lines.</summary>
    private async Task<HttpResponseMessage> PreviewImportAsync(string token, Guid collection, int bytes, int extraPart = 0)
    {
        var file = Padded("Count,Name\n", bytes);
        for (var i = "Count,Name\n".Length; i < file.Length; i++)
            file[i] = (byte)'\n';
        using var form = new MultipartFormDataContent { { new ByteArrayContent(file), "file", "collection.csv" } };
        if (extraPart > 0)
            form.Add(new StringContent(new string('x', extraPart)), "padding");
        var content = new ByteArrayContent(await form.ReadAsByteArrayAsync());
        content.Headers.ContentType = form.Headers.ContentType;
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/collections/{collection}/import/preview") { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.ExpectContinue = true;
        return await _http.SendAsync(request);
    }

    // The import sheet says "up to 2 MB" of file. The multipart envelope adds a few hundred bytes,
    // so the preview has its own limit (CollectionImportLimits.MaxPreviewBodyBytes, 2,113,536) and
    // a file of exactly 2,097,152 bytes is read. Past 2 MB of file, and past the body limit, the
    // answer is the same 413 every other endpoint gives, not the form reader's 400.
    [Fact]
    public async Task An_import_preview_reads_a_2_MB_file_and_anything_larger_is_a_413()
    {
        var token = await TokenAsync();
        var created = await PostAsync(token, "/api/collections", Encoding.UTF8.GetBytes("""{"name":"Import"}"""));
        var collection = Guid.Parse(JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!);

        var atLimit = await PreviewImportAsync(token, collection, 2_097_152);
        var fileTooLarge = await PreviewImportAsync(token, collection, 2_097_153);
        var bodyTooLarge = await PreviewImportAsync(token, collection, 1024, extraPart: 2_113_536);

        Assert.Equal(HttpStatusCode.OK, atLimit.StatusCode);
        Assert.Equal(0, JsonDocument.Parse(await atLimit.Content.ReadAsStringAsync()).RootElement.GetProperty("rows").GetArrayLength());
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, fileTooLarge.StatusCode);
        using (var problem = JsonDocument.Parse(await fileTooLarge.Content.ReadAsStringAsync()))
        {
            Assert.Equal("Request too large", problem.RootElement.GetProperty("title").GetString());
            Assert.Equal("The file is larger than 2 MB. Split it and import each part.", problem.RootElement.GetProperty("detail").GetString());
        }
        await AssertTooLargeAsync(bodyTooLarge);
    }

    private async Task<Guid> ImportCollectionAsync(string token)
    {
        var created = await PostAsync(token, "/api/collections", Encoding.UTF8.GetBytes("""{"name":"Import"}"""));
        return Guid.Parse(JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!);
    }

    private static void AssertUnreadable(HttpStatusCode status, string response, string detail)
    {
        // The framework's own text quotes the body or names Kestrel internals: never sent.
        Assert.StartsWith($"HTTP/1.1 {(int)status} ", response, StringComparison.Ordinal);
        using var problem = JsonDocument.Parse(response[(response.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..]);
        Assert.Equal((int)status, problem.RootElement.GetProperty("status").GetInt32());
        Assert.Equal(detail, problem.RootElement.GetProperty("detail").GetString());
    }

    /// <summary>
    /// Sends a preview request by hand: the headers, then <paramref name="body"/>, then either
    /// half-closes the connection (a body that ended early) or holds it open (a stalled upload),
    /// and returns everything the server wrote back.
    /// </summary>
    private async Task<string> RawPreviewAsync(string token, Guid collection, int contentLength, string body, bool halfClose)
    {
        using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        await socket.ConnectAsync(_http.BaseAddress!.Host, _http.BaseAddress.Port);
        var head =
            $"POST /api/collections/{collection}/import/preview HTTP/1.1\r\n" +
            $"Host: {_http.BaseAddress.Authority}\r\n" +
            $"Authorization: Bearer {token}\r\n" +
            "Content-Type: multipart/form-data; boundary=b\r\n" +
            $"Content-Length: {contentLength}\r\n\r\n";
        await socket.SendAsync(Encoding.ASCII.GetBytes(head + body));
        if (halfClose)
            socket.Shutdown(System.Net.Sockets.SocketShutdown.Send);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var received = new List<byte>();
        var buffer = new byte[4096];
        int read;
        while ((read = await socket.ReceiveAsync(buffer, System.Net.Sockets.SocketFlags.None, timeout.Token)) > 0)
        {
            received.AddRange(buffer.AsSpan(0, read).ToArray());
            var text = Encoding.UTF8.GetString([.. received]);
            var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            // One ProblemDetails body is all that comes back; stop once it is complete.
            if (split >= 0 && text.EndsWith('}'))
                return text;
        }
        return Encoding.UTF8.GetString([.. received]);
    }

    // [ReadFormFirst] reads the form before binding does, so a broken upload now throws inside
    // the pipeline. Each one is the caller's 4xx with a fixed detail, never a bare 500.
    [Fact]
    public async Task A_malformed_multipart_preview_is_a_400_with_a_fixed_detail()
    {
        var token = await TokenAsync();
        var collection = await ImportCollectionAsync(token);
        const string body = "--b\r\nnot a header line\r\n\r\nCount,Name\r\n--b--\r\n";

        var response = await RawPreviewAsync(token, collection, Encoding.ASCII.GetByteCount(body), body, halfClose: false);

        AssertUnreadable(HttpStatusCode.BadRequest, response, "The upload could not be read. Please choose the file again.");
    }

    [Fact]
    public async Task A_preview_body_that_ends_early_is_a_400_with_a_fixed_detail()
    {
        var token = await TokenAsync();
        var collection = await ImportCollectionAsync(token);

        var response = await RawPreviewAsync(token, collection, 1000, "--b\r\nContent-Disposition: form-data; name=\"file\"", halfClose: true);

        AssertUnreadable(HttpStatusCode.BadRequest, response, "The upload could not be read. Please try again.");
    }

    // Kestrel's minimum body data rate (240 B/s after a 5 s grace) ends a stalled upload with a
    // 408. Holds the connection open with a few bytes sent; takes about six seconds.
    [Fact]
    public async Task A_stalled_preview_upload_is_a_408_with_a_fixed_detail()
    {
        var token = await TokenAsync();
        var collection = await ImportCollectionAsync(token);

        var response = await RawPreviewAsync(token, collection, 100_000, "--b\r\n", halfClose: false);

        AssertUnreadable(HttpStatusCode.RequestTimeout, response, "The upload could not be read. Please try again.");
    }
}
