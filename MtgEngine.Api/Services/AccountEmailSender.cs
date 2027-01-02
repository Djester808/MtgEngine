using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Net.Sockets;
using System.Security.Authentication;

namespace MtgEngine.Api.Services;

public interface IAccountEmailSender
{
    /// <exception cref="MailDeliveryException">The mail did not go out.</exception>
    Task SendAsync(string address, string subject, string body, CancellationToken ct);
}

public sealed class AccountEmailSender(IConfiguration config, IHostEnvironment environment, ILogger<AccountEmailSender> logger) : IAccountEmailSender
{
    private const string TimeoutSetting = "Email:Smtp:TimeoutSeconds";
    private const string FromSetting = "Email:From";

    public async Task SendAsync(string address, string subject, string body, CancellationToken ct)
    {
        var host = config["Email:Smtp:Host"];
        if (string.IsNullOrWhiteSpace(host))
        {
            if (!environment.IsDevelopment())
                throw new ConfigurationException("Account email delivery is not configured.");
            logger.LogInformation("Development email to {Address}: {Subject}\n{Body}", address, subject, body);
            return;
        }
        var (from, limit) = ReadSettings(config);
        var started = Stopwatch.GetTimestamp();
        try
        {
            await DeliverAsync(host, limit, from, address, subject, body, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SmtpException or IOException or SocketException or AuthenticationException or FormatException)
        {
            // SmtpClient reports its time limit as a plain failure. Its timer may run a little early.
            // mutation-gate equivalent `Stopwatch.GetElapsedTime(started) >= limit - TimeSpan.FromMilliseconds(100)`: differs only on one exact tick
            var timedOut = Stopwatch.GetElapsedTime(started) > limit - TimeSpan.FromMilliseconds(100);
            var failure = new MailDeliveryException(timedOut ? "timed out" : Cause(ex));
            logger.LogError("{Failure}", failure.Message);
            throw failure;
        }
    }

    /// <summary>The sender address and the time limit; read at start too, so bad ones stop startup.</summary>
    /// <exception cref="ConfigurationException">No mail can go out with these settings.</exception>
    internal static (MailAddress From, TimeSpan Limit) ReadSettings(IConfiguration config)
    {
        if (!MailAddress.TryCreate(config[FromSetting] ?? "no-reply@compleat.local", out var from))
            throw new ConfigurationException($"{FromSetting} must be an email address.");
        if (!int.TryParse(config[TimeoutSetting] ?? "10", CultureInfo.InvariantCulture, out var seconds) || seconds is < 1 or > 60)
            throw new ConfigurationException($"{TimeoutSetting} must be a whole number from 1 to 60.");
        return (from, TimeSpan.FromSeconds(seconds));
    }

    private async Task DeliverAsync(string host, TimeSpan limit, MailAddress from, string address, string subject, string body, CancellationToken ct)
    {
        using var message = new MailMessage(from, new MailAddress(address)) { Subject = subject, Body = body };
        using var smtp = new SmtpClient(host, config.GetValue("Email:Smtp:Port", 587))
        {
            // Ends an async send too. A token would not: SmtpClient ignores it while it connects and
            // while it waits for the server's last answer.
            Timeout = (int)limit.TotalMilliseconds,
            EnableSsl = config.GetValue("Email:Smtp:UseStartTls", true),
            Credentials = new NetworkCredential(config["Email:Smtp:User"], config["Email:Smtp:Password"]),
        };
        await smtp.SendMailAsync(message, ct).ConfigureAwait(false);
    }

    /// <summary>The kinds of error, outermost first. Messages stay out: they can quote the address.</summary>
    private static string Cause(Exception exception)
    {
        var kinds = new List<string>();
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            kinds.Add(ex switch
            {
                SmtpException smtp => $"{ex.GetType().Name} {smtp.StatusCode}",
                SocketException socket => $"{ex.GetType().Name} {socket.SocketErrorCode}",
                _ => ex.GetType().Name,
            });
        }
        return string.Join(" > ", kinds);
    }
}
