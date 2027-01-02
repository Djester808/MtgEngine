using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace MtgEngine.Api.Tests;

/// <summary>
/// What anonymous calls of <c>/health/ready</c> cost (#62): one run of the checks every five seconds,
/// and a log line only when a check says something new. Through the real pipeline.
/// </summary>
public sealed class RememberedHealthTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mtg-health-").FullName;
    private readonly Ticker _clock = new();
    private readonly LogCapture _logs = new();
    private readonly ApiFactory _api;
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;
    private Func<Task<HealthCheckResult>> _check = () => Task.FromResult(HealthCheckResult.Healthy());
    private int _runs;

    public RememberedHealthTests()
    {
        _api = new ApiFactory(("BulkData:Directory", _dir));
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
            services.AddSingleton<ILoggerProvider>(_logs);
            // A rule for one provider, as Windows has for its event log, beats a rule for them all.
            services.AddLogging(logging => logging.AddFilter<LogCapture>((string?)null, LogLevel.Trace));
            services.AddHealthChecks().AddAsyncCheck("extra", () =>
            {
                Interlocked.Increment(ref _runs);
                return _check();
            });
        }));
        _http = _host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
    }

    /// <summary>Only the timestamps are set by hand: a changed time of day must not stretch the five seconds.</summary>
    private sealed class Ticker : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private async Task<string> ReadyAsync()
    {
        using var response = await _http.GetAsync(new Uri("/health/ready", UriKind.Relative));
        return await response.Content.ReadAsStringAsync();
    }

    private Task<string> ReadyLaterAsync()
    {
        _clock.Advance(TimeSpan.FromSeconds(5));
        return ReadyAsync();
    }

    private void Says(HealthCheckResult result) => _check = () => Task.FromResult(result);

    /// <summary>Every line about the extra check; the framework's own begin in the same way.</summary>
    private LogCapture.Entry[] Lines() =>
        [.. _logs.Entries.Where(e => e.Message.StartsWith("Health check extra", StringComparison.Ordinal))];

    [Fact]
    public async Task An_answer_is_kept_for_five_seconds()
    {
        await ReadyAsync();
        Says(HealthCheckResult.Unhealthy("Broken."));
        _clock.Advance(TimeSpan.FromSeconds(5) - TimeSpan.FromTicks(1));
        Assert.DoesNotContain("Broken.", await ReadyAsync(), StringComparison.Ordinal);
        Assert.Equal(1, _runs);

        _clock.Advance(TimeSpan.FromTicks(1));

        Assert.Contains("Broken.", await ReadyAsync(), StringComparison.Ordinal);
        Assert.Equal(2, _runs);
    }

    [Fact]
    public async Task Live_is_answered_at_once_and_runs_nothing()
    {
        Assert.Equal("""{"status":"healthy"}""", await _http.GetStringAsync(new Uri("/health/live", UriKind.Relative)));

        Assert.Equal(0, _runs);
    }

    [Fact]
    public async Task Only_a_change_is_logged()
    {
        await ReadyAsync();
        await ReadyLaterAsync();
        Assert.Empty(Lines());

        Says(HealthCheckResult.Degraded("Slow."));
        await ReadyLaterAsync();
        await ReadyLaterAsync();
        Says(HealthCheckResult.Degraded("Slower."));
        await ReadyLaterAsync();
        Says(HealthCheckResult.Unhealthy("Slower."));
        await ReadyLaterAsync();
        Says(HealthCheckResult.Healthy());
        await ReadyLaterAsync();
        await ReadyLaterAsync();

        Assert.Equal(7 + 1, _runs);
        Assert.Equal(
            [
                (LogLevel.Warning, "Health check extra is now Degraded: Slow."),
                (LogLevel.Warning, "Health check extra is now Degraded: Slower."),
                (LogLevel.Error, "Health check extra is now Unhealthy: Slower."),
                (LogLevel.Information, "Health check extra is now Healthy: (null)"),
            ],
            Lines().Select(e => (e.Level, e.Message)));
    }

    [Fact]
    public async Task A_check_that_keeps_throwing_is_logged_once_with_its_exception()
    {
        var failure = 0;
        _check = () => throw new InvalidOperationException($"Failure {++failure}");

        await ReadyAsync();
        await ReadyLaterAsync();

        Assert.Equal(2, failure);
        var line = Assert.Single(Lines());
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Equal("Failure 1", Assert.IsType<InvalidOperationException>(line.Exception).Message);
    }

    [Fact]
    public async Task Callers_share_a_run_and_one_that_leaves_does_not_end_it()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var end = new TaskCompletionSource<HealthCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _check = () =>
        {
            started.TrySetResult();
            return end.Task;
        };
        // What the address asks, called directly so that the second caller is surely there in time.
        var health = _host.Services.GetRequiredService<HealthCheckService>();
        using var gone = new CancellationTokenSource();
        var first = health.CheckHealthAsync(gone.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // A slow run is not started again, however long it takes.
        _clock.Advance(TimeSpan.FromMinutes(1));
        var second = health.CheckHealthAsync();

        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(10)));
        end.SetResult(HealthCheckResult.Healthy("Done."));

        Assert.Equal("Done.", (await second.WaitAsync(TimeSpan.FromSeconds(10))).Entries["extra"].Description);
        Assert.Equal(1, _runs);
    }
}
