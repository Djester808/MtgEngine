using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// A code counts as sent only when its mail went out (MtgEngine#1264): a failed send starts no wait
/// and spends no older code. Every request gets its own context, as in the running API.
/// </summary>
public sealed class AccountMailFailureTests : IDisposable
{
    private const string Password = "ValidPassword!123";
    private const string Address = "nissa@example.test";

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"mail-{Guid.NewGuid():N}.db");
    private readonly List<MtgEngineDbContext> _contexts = [];
    private readonly Mailbox _mail = new();
    private readonly ManualClock _clock = new();
    private readonly LogCapture _log = new();
    private readonly TokenService _tokens;

    public AccountMailFailureTests()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:Secret"] = new('k', 64) }).Build();
        _tokens = new(config, new TestHostEnvironment());
        Db().Database.EnsureCreated();
    }

    private MtgEngineDbContext Db()
    {
        var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite($"Data Source={_file};Pooling=False").Options);
        _contexts.Add(db);
        return db;
    }

    private AccountManagementService Request() => new(Db(), _tokens, _mail, _clock, _log.For<AccountManagementService>());

    private async Task<Guid> RegisterAsync()
    {
        await Request().RegisterAsync(new("Nissa", Address, Password, true), "Test browser", default);
        return (await Db().Users.SingleAsync()).Id;
    }

    [Fact]
    public async Task After_a_failed_send_the_next_press_sends_at_once()
    {
        var id = await RegisterAsync();
        _clock.Advance(TimeSpan.FromMinutes(2));
        _mail.Fails = true;
        await Assert.ThrowsAsync<MailDeliveryException>(() => Request().ResendAsync(id, default));
        _mail.Fails = false;

        Assert.Equal(new EmailVerificationResend(true, 60), await Request().ResendAsync(id, default));

        await Request().VerifyAsync(id, _mail.Code, default);
        Assert.True((await Request().GetAsync(id, default)).EmailVerified);
    }

    [Fact]
    public async Task An_older_code_that_arrived_still_works_after_a_failed_resend()
    {
        var id = await RegisterAsync();
        var arrived = _mail.Code;
        _clock.Advance(TimeSpan.FromMinutes(2));
        _mail.Fails = true;
        await Assert.ThrowsAsync<MailDeliveryException>(() => Request().ResendAsync(id, default));

        await Request().VerifyAsync(id, arrived, default);

        Assert.True((await Request().GetAsync(id, default)).EmailVerified);
    }

    [Fact]
    public async Task The_wait_and_the_ten_minutes_count_from_when_the_mail_went_out()
    {
        var id = await RegisterAsync();
        _clock.Advance(TimeSpan.FromMinutes(2));
        _mail.BeforeDelivery = () => { _clock.Advance(TimeSpan.FromSeconds(9)); return Task.CompletedTask; };

        Assert.Equal(new EmailVerificationResend(true, 60), await Request().ResendAsync(id, default));

        _clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        await Request().VerifyAsync(id, _mail.Code, default);
    }

    [Fact]
    public async Task Of_two_presses_at_once_one_sends_and_the_other_waits_its_minute()
    {
        var id = await RegisterAsync();
        _clock.Advance(TimeSpan.FromMinutes(2));
        var (first, second) = await PressTwiceAsync(id, firstFails: false);

        Assert.Equal(new EmailVerificationResend(true, 60), await first);
        Assert.Equal(new EmailVerificationResend(false, 60), await second);
        Assert.Equal(2, _mail.Attempts); // the registration and one resend
    }

    [Fact]
    public async Task Of_two_presses_at_once_the_second_sends_when_the_first_failed()
    {
        var id = await RegisterAsync();
        _clock.Advance(TimeSpan.FromMinutes(2));
        var (first, second) = await PressTwiceAsync(id, firstFails: true);

        await Assert.ThrowsAsync<MailDeliveryException>(() => first);
        Assert.Equal(new EmailVerificationResend(true, 60), await second);
    }

    [Fact]
    public async Task A_press_does_not_wait_long_behind_a_send_that_hangs()
    {
        var id = await RegisterAsync();
        _clock.Advance(TimeSpan.FromMinutes(2));
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mail.BeforeDelivery = () => goOn.Task;
        var hanging = Request().ResendAsync(id, default);

        var gaveUp = await Assert.ThrowsAsync<MailDeliveryException>(() => Request().ResendAsync(id, default).WaitAsync(TimeSpan.FromSeconds(8)));
        Assert.Equal("Account email was not sent: another send is still running.", gaveUp.Message);

        // Giving up must not open the lock for a third press: one mail is still on its way.
        await Assert.ThrowsAsync<MailDeliveryException>(() => Request().ResendAsync(id, default).WaitAsync(TimeSpan.FromSeconds(8)));
        Assert.Equal(2, _mail.Attempts); // the registration and the hanging one
        goOn.SetResult();
        Assert.True((await hanging).Sent);
    }

    [Fact]
    public async Task A_recovery_that_gives_up_its_turn_is_silent_to_the_caller_and_logged_without_the_address()
    {
        var id = await RegisterAsync();
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mail.BeforeDelivery = () => goOn.Task;
        var hanging = Request().ForgotAsync(Address, default);

        await Request().ForgotAsync(Address, default).WaitAsync(TimeSpan.FromSeconds(8));

        var entry = Assert.Single(_log.Entries);
        Assert.Equal((LogLevel.Warning, $"Account email was not sent: another send is still running. Account {id}, reset.", null), (entry.Level, entry.Message, entry.Exception));
        goOn.SetResult();
        await hanging;
    }

    /// <summary>The second press starts while the first one's mail is still on its way.</summary>
    private async Task<(Task<EmailVerificationResend> First, Task<EmailVerificationResend> Second)> PressTwiceAsync(Guid id, bool firstFails)
    {
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mail.BeforeDelivery = async () =>
        {
            _mail.BeforeDelivery = null;
            sending.SetResult();
            await goOn.Task;
            if (firstFails)
                throw new MailDeliveryException("test");
        };
        var first = Request().ResendAsync(id, default);
        await sending.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = Request().ResendAsync(id, default);
        // Without the lock the second press gets through here; with it, it cannot finish.
        await Task.WhenAny(second, Task.Delay(TimeSpan.FromMilliseconds(300)));
        goOn.SetResult();
        await Task.WhenAny(Task.WhenAll(first, second), Task.Delay(TimeSpan.FromSeconds(10)));
        return (first, second);
    }

    [Fact]
    public async Task A_browser_that_goes_away_during_the_send_still_starts_the_wait()
    {
        var id = await RegisterAsync();
        _clock.Advance(TimeSpan.FromMinutes(2));
        using var browser = new CancellationTokenSource();
        _mail.BeforeDelivery = () => browser.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Request().ResendAsync(id, browser.Token));

        _mail.BeforeDelivery = null;
        Assert.Equal(new EmailVerificationResend(false, 60), await Request().ResendAsync(id, default));
        await Request().VerifyAsync(id, _mail.Code, default);
    }

    [Fact]
    public async Task A_code_mailed_to_the_old_address_cannot_confirm_the_new_one()
    {
        var id = await RegisterAsync();
        _clock.Advance(TimeSpan.FromMinutes(2));
        _mail.BeforeDelivery = async () =>
        {
            await using var db = Db();
            await db.Users.ExecuteUpdateAsync(u => u.SetProperty(x => x.Email, "new@example.test"));
            await db.AccountCodes.ExecuteDeleteAsync();
        };

        Assert.Equal(new EmailVerificationResend(false, 0), await Request().ResendAsync(id, default));

        await Assert.ThrowsAsync<InvalidRequestException>(() => Request().VerifyAsync(id, _mail.Code, default));
    }

    [Fact]
    public async Task Registration_succeeds_when_its_mail_fails_and_a_new_code_can_be_sent_at_once()
    {
        _mail.Fails = true;
        var id = await RegisterAsync();
        _mail.Fails = false;

        Assert.Equal(new EmailVerificationResend(true, 60), await Request().ResendAsync(id, default));
    }

    [Fact]
    public async Task An_email_change_succeeds_when_its_mail_fails_and_a_new_code_can_be_sent_at_once()
    {
        var id = await RegisterAsync();
        _mail.Fails = true;
        await Request().ChangeEmailAsync(id, new(Password, "new@example.test"), default);
        _mail.Fails = false;

        Assert.Equal("new@example.test", (await Request().GetAsync(id, default)).Email);
        Assert.Equal(new EmailVerificationResend(true, 60), await Request().ResendAsync(id, default));
        Assert.Equal("new@example.test", _mail.Address);
    }

    [Fact]
    public async Task An_email_change_mails_the_new_address_a_code_that_confirms_it()
    {
        var id = await RegisterAsync();

        await Request().ChangeEmailAsync(id, new(Password, "new@example.test"), default);

        Assert.Equal("new@example.test", _mail.Address);
        await Request().VerifyAsync(id, _mail.Code, default);
        Assert.True((await Request().GetAsync(id, default)).EmailVerified);
    }

    /// <summary>One code in ten starts with a zero, so a hundred show a lost one.</summary>
    [Fact]
    public async Task Every_code_has_six_digits()
    {
        var id = await RegisterAsync();
        for (var i = 0; i < 100; i++)
        {
            _clock.Advance(TimeSpan.FromMinutes(2));
            await Request().ResendAsync(id, default);
            Assert.Matches("^[0-9]{6}$", _mail.Code);
        }
    }

    [Fact]
    public async Task Password_recovery_keeps_quiet_about_a_failed_mail_and_the_next_request_sends()
    {
        await RegisterAsync();
        await Request().ForgotAsync(Address, default);
        var arrived = _mail.Code;
        _clock.Advance(TimeSpan.FromMinutes(2));
        _mail.Fails = true;
        await Request().ForgotAsync(Address, default); // the same silence as for an unknown address
        _mail.Fails = false;
        var attempts = _mail.Attempts;

        // No wait after the failure, and the code that now arrives spends the older one.
        await Request().ForgotAsync(Address, default);
        Assert.Equal(attempts + 1, _mail.Attempts);
        await Assert.ThrowsAsync<InvalidRequestException>(() => Request().ResetAsync(new(Address, arrived, "ReplacementPassword!123"), null, default));
        await Request().ResetAsync(new(Address, _mail.Code, "ReplacementPassword!123"), null, default);
    }

    public void Dispose()
    {
        _contexts.ForEach(c => c.Dispose());
        File.Delete(_file);
    }

    private sealed class Mailbox : IAccountEmailSender
    {
        public bool Fails { get; set; }
        public Func<Task>? BeforeDelivery { get; set; }
        public int Attempts { get; private set; }
        public string Address { get; private set; } = "";
        public string Code { get; private set; } = "";

        public async Task SendAsync(string address, string subject, string body, CancellationToken ct)
        {
            Attempts++;
            if (BeforeDelivery is { } before)
                await before();
            ct.ThrowIfCancellationRequested();
            if (Fails)
                throw new MailDeliveryException("test");
            Address = address;
            Code = Regex.Match(body, "code is ([0-9]+)", RegexOptions.None, TimeSpan.FromSeconds(1)).Groups[1].Value;
        }
    }
}
