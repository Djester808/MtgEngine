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
        // SmtpClient.Timeout does not apply to an async send, so the limit is a token.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(config.GetValue("Email:Smtp:TimeoutSeconds", 10)));
        try
        {
            await DeliverAsync(host, address, subject, body, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is SmtpException or IOException or SocketException
            or AuthenticationException or FormatException or OperationCanceledException)
        {
            var failure = new MailDeliveryException(Cause(ex));
            logger.LogError("{Failure}", failure.Message);
            throw failure;
        }
    }

    private async Task DeliverAsync(string host, string address, string subject, string body, CancellationToken ct)
    {
        using var message = new MailMessage(config["Email:From"] ?? "no-reply@compleat.local", address, subject, body);
        using var smtp = new SmtpClient(host, config.GetValue("Email:Smtp:Port", 587))
        {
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
