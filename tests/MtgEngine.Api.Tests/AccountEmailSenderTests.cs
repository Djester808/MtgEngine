using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The real mail sender against a mail server on this machine that accepts, refuses or never
/// answers (MtgEngine#1264). The refusal quotes the address and the whole mail, as real ones can.
/// </summary>
public sealed class AccountEmailSenderTests : IDisposable
{
    private const string Address = "nissa@example.test";
    private readonly MailServer _server = new();
    private readonly LogCapture _log = new();

    private AccountEmailSender Sender(int port, string timeout = "5") => new(
        new ConfigurationBuilder().AddInMemoryCollection(Settings(port, timeout).ToDictionary(s => s.Key, s => (string?)s.Value)).Build(),
        new TestHostEnvironment(), _log.For<AccountEmailSender>());

    private static (string Key, string Value)[] Settings(int port, string timeout = "5") =>
    [
        ("Email:Smtp:Host", "127.0.0.1"),
        ("Email:Smtp:Port", port.ToString(CultureInfo.InvariantCulture)),
        ("Email:Smtp:UseStartTls", "false"),
        ("Email:Smtp:TimeoutSeconds", timeout),
    ];

    [Fact]
    public async Task A_refusal_names_its_kind_and_neither_address_nor_code()
    {
        _server.Answer = MailServer.Mode.Refuse;

        var failure = await Assert.ThrowsAsync<MailDeliveryException>(() => Sender(_server.Port).SendAsync(Address, "Subject", "Your code is 482913.", default));

        Assert.Contains(Address, _server.Refusal, StringComparison.Ordinal);
        Assert.Contains("482913", _server.Refusal, StringComparison.Ordinal);
        Assert.Equal("Account email was not sent: SmtpException TransactionFailed.", failure.Message);
        Assert.Null(failure.InnerException);
        var entry = Assert.Single(_log.Entries);
        Assert.Equal((LogLevel.Error, failure.Message, null), (entry.Level, entry.Message, entry.Exception));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_server_that_stops_answering_is_given_up_after_the_time_limit(bool takesTheMail)
    {
        _server.Answer = takesTheMail ? MailServer.Mode.TakesAndStaysSilent : MailServer.Mode.Silent;
        var watch = Stopwatch.StartNew();

        var failure = await Assert.ThrowsAsync<MailDeliveryException>(() =>
            Sender(_server.Port, timeout: "1").SendAsync(Address, "Subject", "Body", default).WaitAsync(TimeSpan.FromSeconds(20)));

        Assert.InRange(watch.Elapsed.TotalSeconds, 0.9, 8); // below the 10 s that apply without the setting
        Assert.Equal("Account email was not sent: timed out.", failure.Message);
        Assert.Equal(takesTheMail, _server.Refusal.Contains("Body", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Email:Smtp:TimeoutSeconds", "-1")]
    [InlineData("Email:Smtp:TimeoutSeconds", "0")]
    [InlineData("Email:Smtp:TimeoutSeconds", "61")]
    [InlineData("Email:From", "")]
    [InlineData("Email:From", "no address")]
    public void Mail_settings_no_mail_can_go_out_with_stop_startup(string key, string value)
    {
        using var api = new ApiFactory((key, value));

        var refused = Assert.Throws<ConfigurationException>(() => api.CreateClient());

        Assert.Contains(key, refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("60")]
    public void The_shortest_and_the_longest_time_limit_are_accepted(string seconds)
    {
        using var api = new ApiFactory(("Email:Smtp:TimeoutSeconds", seconds), ("Email:From", "cards@example.test"));

        using var http = api.CreateClient();
    }

    [Fact]
    public async Task A_server_that_is_not_there_is_named_by_its_socket_error()
    {
        _server.Dispose();

        var failure = await Assert.ThrowsAsync<MailDeliveryException>(() => Sender(_server.Port).SendAsync(Address, "Subject", "Body", default));

        Assert.Equal("Account email was not sent: SmtpException GeneralFailure > SocketException ConnectionRefused.", failure.Message);
    }

    [Fact]
    public async Task An_address_no_mail_can_go_to_is_a_failed_mail()
    {
        await Assert.ThrowsAsync<MailDeliveryException>(() => Sender(_server.Port).SendAsync("no address", "Subject", "Body", default));
    }

    [Fact]
    public async Task A_caller_who_cancels_gets_a_cancellation_not_a_failed_mail()
    {
        _server.Answer = MailServer.Mode.Silent;
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Sender(_server.Port).SendAsync(Address, "Subject", "Body", caller.Token));

        Assert.Empty(_log.Entries);
    }

    [Fact]
    public async Task A_refused_resend_is_one_safe_502_and_the_next_press_sends()
    {
        using var api = new ApiFactory(Settings(_server.Port));
        using var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<ILoggerProvider>(_log)));
        using var http = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
        _server.Answer = MailServer.Mode.Refuse;
        var registered = await http.SendAsync(ApiFactory.Post("/api/auth/register", new { username = "Nissa", email = Address, password = ApiFactory.Password, acceptedTerms = true }));
        Assert.Equal(HttpStatusCode.OK, registered.StatusCode);
        var token = (await registered.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;

        var refused = await http.SendAsync(ApiFactory.Post("/api/account/verify-email/resend", new { }, token));

        Assert.Equal(HttpStatusCode.BadGateway, refused.StatusCode);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Email not sent", problem.GetProperty("title").GetString());
        Assert.Equal("We could not send the email. Please try again.", problem.GetProperty("detail").GetString());
        var code = Regex.Match(_server.Refusal, "code is ([0-9]{6})", RegexOptions.None, TimeSpan.FromSeconds(1)).Groups[1].Value;
        Assert.Equal(6, code.Length);
        Assert.Contains(_log.Entries, e => e.Message.Contains("SmtpException TransactionFailed", StringComparison.Ordinal));
        Assert.DoesNotContain(_log.Entries, e => $"{e.Message} {e.Exception}".Contains(Address, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(_log.Entries, e => $"{e.Message} {e.Exception}".Contains($"code is {code}", StringComparison.Ordinal));

        _server.Answer = MailServer.Mode.Accept;
        var sent = await http.SendAsync(ApiFactory.Post("/api/account/verify-email/resend", new { }, token));
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        Assert.True((await sent.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sent").GetBoolean());
    }

    public void Dispose()
    {
        _server.Dispose();
        _log.Dispose();
    }

    private sealed class MailServer : IDisposable
    {
        public enum Mode { Accept, Refuse, Silent, TakesAndStaysSilent }

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();

        public Mode Answer { get; set; }
        public int Port { get; }
        public string Refusal { get; private set; } = "";

        public MailServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptAsync();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                    _ = TalkAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // The test is over.
            }
        }

        private async Task TalkAsync(TcpClient client)
        {
            using var _ = client;
            try
            {
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII);
                await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
                if (Answer == Mode.Silent)
                    await Task.Delay(Timeout.Infinite, _stop.Token);
                await writer.WriteLineAsync("220 test");
                while (await reader.ReadLineAsync(_stop.Token) is { } line)
                {
                    if (line.StartsWith("QUIT", StringComparison.Ordinal))
                        return;
                    if (line != "DATA")
                    {
                        await writer.WriteLineAsync("250 ok");
                        continue;
                    }
                    await writer.WriteLineAsync("354 go on");
                    var mail = new StringBuilder();
                    while (await reader.ReadLineAsync(_stop.Token) is { } text && text != ".")
                        mail.Append(text).Append(' ');
                    Refusal = $"554 refused: {mail}";
                    if (Answer == Mode.TakesAndStaysSilent)
                        await Task.Delay(Timeout.Infinite, _stop.Token);
                    await writer.WriteLineAsync(Answer == Mode.Refuse ? Refusal : "250 ok");
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                // The client or the test is gone.
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }
}
