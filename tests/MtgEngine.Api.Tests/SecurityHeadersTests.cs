using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The security headers on API responses and the Content-Security-Policy report sink,
/// through the real pipeline.
/// </summary>
public sealed class SecurityHeadersTests : IDisposable
{
    private readonly ApiFactory _api = new();

    public void Dispose() => _api.Dispose();

    private static void AssertBaseHeaders(HttpResponseMessage response)
    {
        Assert.Equal("nosniff", Single(response, "X-Content-Type-Options"));
        Assert.Equal("DENY", Single(response, "X-Frame-Options"));
        Assert.Equal("no-referrer", Single(response, "Referrer-Policy"));
        Assert.Equal("camera=(), microphone=(), geolocation=()", Single(response, "Permissions-Policy"));
    }

    private static string? Single(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? Assert.Single(values) : null;

    [Fact]
    public async Task A_json_response_carries_every_header_and_a_policy_that_loads_nothing()
    {
        var response = await _api.Client().SendAsync(ApiFactory.Get("/api/rules/meta"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertBaseHeaders(response);
        Assert.Equal("default-src 'none'; frame-ancestors 'none'", Single(response, "Content-Security-Policy"));
    }

    [Fact]
    public async Task A_problem_details_written_by_the_exception_handler_keeps_the_headers()
    {
        // The handler clears the failed response before it writes the ProblemDetails, so a
        // header set ahead of the endpoint would be gone by now.
        var response = await _api.Client().SendAsync(ApiFactory.Get("/api/rules/groups/9999"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("\"status\":404", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        AssertBaseHeaders(response);
        Assert.Equal("default-src 'none'; frame-ancestors 'none'", Single(response, "Content-Security-Policy"));
    }

    [Fact]
    public async Task A_refused_request_carries_the_headers()
    {
        var response = await _api.Client().SendAsync(ApiFactory.Get("/api/collections"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        AssertBaseHeaders(response);
        Assert.NotNull(Single(response, "Content-Security-Policy"));
    }

    private HttpClient ClientIn(string environment) =>
        _api.WithWebHostBuilder(b => b.UseEnvironment(environment))
            .CreateClient(new() { BaseAddress = new Uri("https://localhost") });

    [Fact]
    public async Task Swagger_in_development_is_left_without_a_policy_but_keeps_the_other_headers()
    {
        var http = ClientIn("Development");
        var response = await http.SendAsync(ApiFactory.Get("/swagger/index.html"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertBaseHeaders(response);
        Assert.Null(Single(response, "Content-Security-Policy"));

        // Only Swagger: the API itself keeps its policy in Development too.
        var api = await http.SendAsync(ApiFactory.Get("/api/rules/meta"));
        Assert.Equal("default-src 'none'; frame-ancestors 'none'", Single(api, "Content-Security-Policy"));
    }

    [Fact]
    public async Task Swagger_paths_outside_development_carry_the_policy()
    {
        var response = await ClientIn("Production").SendAsync(ApiFactory.Get("/swagger/index.html"));

        AssertBaseHeaders(response);
        Assert.Equal("default-src 'none'; frame-ancestors 'none'", Single(response, "Content-Security-Policy"));
    }

    // ---- Report sink -----------------------------------------

    private static HttpRequestMessage Report(string json, string mediaType = "application/csp-report") =>
        new(HttpMethod.Post, "/api/csp-reports")
        {
            Content = new StringContent(json, Encoding.UTF8, new MediaTypeHeaderValue(mediaType)),
        };

    private const string ViolationJson = """
        {"csp-report":{
          "document-uri":"https://app.example/deck/1",
          "effective-directive":"img-src",
          "blocked-uri":"https://evil.example/x.png\nCSP violation: forged",
          "source-file":"https://app.example/main.js",
          "line-number":12}}
        """;

    [Fact]
    public async Task An_anonymous_report_is_logged_with_control_characters_neutralised()
    {
        var logs = new CapturedLogs();
        using var api = _api.WithWebHostBuilder(b =>
            b.ConfigureTestServices(s => s.AddSingleton<ILoggerProvider>(logs)));
        var http = api.CreateClient(new() { BaseAddress = new Uri("https://localhost") });

        var response = await http.SendAsync(Report(ViolationJson));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var line = Assert.Single(logs.Lines, l => l.StartsWith("CSP violation:", StringComparison.Ordinal));
        Assert.Equal(
            "CSP violation: img-src blocked https://evil.example/x.png?CSP violation: forged on https://app.example/deck/1 (https://app.example/main.js:12)",
            line);
    }

    [Fact]
    public async Task A_report_with_missing_fields_is_logged_with_placeholders()
    {
        var logs = new CapturedLogs();
        using var api = _api.WithWebHostBuilder(b =>
            b.ConfigureTestServices(s => s.AddSingleton<ILoggerProvider>(logs)));
        var http = api.CreateClient(new() { BaseAddress = new Uri("https://localhost") });

        var response = await http.SendAsync(Report("""{"csp-report":{"effective-directive":"script-src-elem"}}"""));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Contains("CSP violation: script-src-elem blocked - on - (-:-)", logs.Lines);
    }

    [Fact]
    public async Task A_report_sent_as_plain_json_is_refused()
    {
        var response = await _api.Client().SendAsync(Report(ViolationJson, "text/plain"));

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task A_body_without_a_report_is_refused()
    {
        var response = await _api.Client().SendAsync(Report("""{"other":{}}"""));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_field_past_the_cap_is_refused()
    {
        var longUri = "https://evil.example/" + new string('a', 2048);
        var response = await _api.Client().SendAsync(Report($$$"""{"csp-report":{"blocked-uri":"{{{longUri}}}"}}"""));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_body_past_the_size_limit_is_a_413_problem_with_a_fixed_detail()
    {
        // Kestrel throws this when a body passes [RequestSizeLimit] (16 KB on the report sink).
        // TestServer does not enforce the limit, so the handler is driven directly; the 413 on
        // a real Kestrel host is in the PR's runtime evidence.
        var http = new DefaultHttpContext();
        http.Request.Path = "/api/csp-reports";
        http.Response.Body = new MemoryStream();
        var tooLarge = new BadHttpRequestException(
            "Request body too large. The max request body size is 16384 bytes.", StatusCodes.Status413PayloadTooLarge);

        var handled = await new AiExceptionHandler(NullLogger<AiExceptionHandler>.Instance)
            .TryHandleAsync(http, tooLarge, CancellationToken.None);

        Assert.True(handled);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, http.Response.StatusCode);
        http.Response.Body.Position = 0;
        using var body = await System.Text.Json.JsonDocument.ParseAsync(http.Response.Body);
        Assert.Equal(413, body.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("Request too large", body.RootElement.GetProperty("title").GetString());
        Assert.Equal("The request body is too large.", body.RootElement.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task A_bad_request_other_than_too_large_is_left_to_the_framework()
    {
        var http = new DefaultHttpContext();
        var handled = await new AiExceptionHandler(NullLogger<AiExceptionHandler>.Instance)
            .TryHandleAsync(http, new BadHttpRequestException("Malformed", StatusCodes.Status400BadRequest), CancellationToken.None);

        Assert.False(handled);
    }

    [Fact]
    public async Task Unicode_separators_and_bidi_controls_are_neutralised_in_the_log()
    {
        var logs = new CapturedLogs();
        using var api = _api.WithWebHostBuilder(b =>
            b.ConfigureTestServices(s => s.AddSingleton<ILoggerProvider>(logs)));
        var http = api.CreateClient(new() { BaseAddress = new Uri("https://localhost") });

        var response = await http.SendAsync(Report("""{"csp-report":{"effective-directive":"img-src","blocked-uri":"a\u2028b\u2029c\u202Ed\u200Fe"}}"""));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Contains("CSP violation: img-src blocked a?b?c?d?e on - (-:-)", logs.Lines);
    }

    private sealed class CapturedLogs : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _lines = new();

        public IReadOnlyCollection<string> Lines => _lines;

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                _lines.Enqueue(formatter(state, exception));
        }

        public void Dispose()
        {
        }
    }
}
