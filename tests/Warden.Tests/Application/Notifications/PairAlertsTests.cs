using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Warden.Application.Configuration;
using Warden.Application.Notifications;
using Warden.Infrastructure.Notifications;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Application.Notifications;

public class PairAlertsTests
{
    private const string Crashed = "MAIN SERVICE CRASHED";
    private const string Recovered = "SERVICE RECOVERED";
    private const string Summary = "REPEATED ALERTS";

    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    private readonly Mock<IEmailNotifier> _emailNotifierMock = new();
    private readonly FakeEmailOutbox _outbox = new();
    private readonly CapturingLogger<PairAlerts> _logger = new();
    private readonly ObservableTimeProvider _time = new(new DateTimeOffset(2026, 11, 29, 18, 0, 0, TimeSpan.Zero));
    private readonly List<(string Subject, string Message)> _emails = [];
    private volatile bool _isMailServerDown;

    public PairAlertsTests()
    {
        _time.SetLocalTimeZone(TimeZoneInfo.Utc);
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("TestPair", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()))
            .Returns((string _, string subject, string message, IReadOnlyList<string> _, EmailRecipientField _) =>
            {
                if (_isMailServerDown)
                    return Task.FromException(new IOException("SMTP down"));

                _emails.Add((subject, message));
                return Task.CompletedTask;
            });
    }

    private PairAlerts CreateAlerts(TimeSpan? cooldown = null)
        => new("TestPair", cooldown ?? Cooldown, _emailNotifierMock.Object, _outbox, _logger, _time);

    private static async Task SendAsync(PairAlerts alerts, string subject, int times)
    {
        for (var i = 1; i <= times; i++)
            await alerts.SendAsync(subject, $"{subject} number {i}");
    }

    /// <summary>
    /// Waits for all emails that are being sent and returns their subjects.
    /// </summary>
    private async Task<IEnumerable<string>> GetSubjectsAsync(PairAlerts alerts)
    {
        await alerts.PendingEmails.WaitAsync(TimeSpan.FromSeconds(5));
        return _emails.Select(email => email.Subject);
    }

    /// <summary>
    /// Returns how long Warden tries to send an email although the mail server is down. The clock only moves while the email is waiting
    /// for its next attempt. Each time, it moves as far as the longest pause between two attempts.
    /// </summary>
    private async Task<TimeSpan> GetTimeUntilWardenGivesUpAsync(PairAlerts alerts)
    {
        for (var pause = 1; ; pause++)
        {
            await Wait.UntilAsync(() => _time.Waits == pause || alerts.PendingEmails.IsCompleted);
            if (alerts.PendingEmails.IsCompleted)
                return _time.GetUtcNow() - _time.Start;

            _time.Advance(TimeSpan.FromMinutes(15));
        }
    }

    // [B]OUNDARY: The first three alerts of a kind are sent at once, the next ones are collected. Other kinds are not affected.
    [Fact]
    public async Task SendAsync_CollectsAlerts_AfterThreeOfTheSameKind()
    {
        // Arrange
        var sut = CreateAlerts();

        // Act
        await SendAsync(sut, Crashed, times: 5);
        await SendAsync(sut, Recovered, times: 1);

        // Assert
        Assert.Equal([Crashed, Crashed, Crashed, Recovered], await GetSubjectsAsync(sut));
        Assert.Equal(["MAIN SERVICE CRASHED number 3", "", "Time: 2026-11-29 18:00:00 +00:00"], _emails[2].Message.Split(Environment.NewLine));
    }

    // [B]OUNDARY: The summary is sent exactly when the cooldown has passed since the first collected alert
    [Fact]
    public async Task SendDueSummary_SendsCollectedAlerts_AfterCooldown()
    {
        // Arrange
        var sut = CreateAlerts();
        await SendAsync(sut, Crashed, times: 3);
        await SendAsync(sut, Recovered, times: 3);
        _time.Advance(TimeSpan.FromMinutes(2));
        await SendAsync(sut, Crashed, times: 2);
        _time.Advance(TimeSpan.FromMinutes(1));
        await SendAsync(sut, Recovered, times: 1);

        // Act
        _time.Advance(TimeSpan.FromMinutes(9) - Tick);
        sut.SendDueSummary();
        var emailsBeforeCooldown = (await GetSubjectsAsync(sut)).Count();
        _time.Advance(Tick);
        sut.SendDueSummary();
        sut.SendDueSummary(); // Must not send it twice

        // Assert
        Assert.Equal(6, emailsBeforeCooldown);
        Assert.Equal(7, (await GetSubjectsAsync(sut)).Count());
        Assert.Equal(Summary, _emails[6].Subject);
        Assert.Equal(
            [
                "These alerts for TestPair were repeated so often that they are sent together (since 2026-11-29 18:02:00 +00:00):",
                "- 2 x MAIN SERVICE CRASHED",
                "- 1 x SERVICE RECOVERED",
                "",
                "The latest alert was SERVICE RECOVERED at 2026-11-29 18:03:00 +00:00:",
                "SERVICE RECOVERED number 1",
                "",
                "All alerts are also in the log.",
                "",
                "Time: 2026-11-29 18:12:00 +00:00"
            ],
            _emails[6].Message.Split(Environment.NewLine));
    }

    // [C]ROSS-CHECK: The summary names the latest alert, even if it was already sent. Otherwise, it would show an outdated state.
    [Fact]
    public async Task SendDueSummary_NamesLatestAlert_EvenIfItWasSentAtOnce()
    {
        // Arrange
        var sut = CreateAlerts();
        await SendAsync(sut, Crashed, times: 4);
        _time.Advance(TimeSpan.FromMinutes(1));
        await SendAsync(sut, Recovered, times: 1);

        // Act
        _time.Advance(Cooldown);
        sut.SendDueSummary();

        // Assert
        Assert.Equal([Crashed, Crashed, Crashed, Recovered, Summary], await GetSubjectsAsync(sut));
        Assert.Contains("- 1 x MAIN SERVICE CRASHED", _emails[4].Message);
        Assert.Contains("The latest alert was SERVICE RECOVERED at 2026-11-29 18:01:00", _emails[4].Message);
    }

    // [B]OUNDARY: After exactly one cooldown, alerts are sent at once again
    [Fact]
    public async Task SendAsync_SendsAlertsAtOnceAgain_AfterCooldown()
    {
        foreach (var (pause, expectedEmails) in new[] { (Cooldown - Tick, 3), (Cooldown, 4) })
        {
            // Arrange
            _emails.Clear();
            var sut = CreateAlerts();
            await SendAsync(sut, Crashed, times: 3);
            _time.Advance(pause);

            // Act
            await SendAsync(sut, Crashed, times: 1);

            // Assert
            Assert.Equal(expectedEmails, (await GetSubjectsAsync(sut)).Count());
        }
    }

    // [C]ROSS-CHECK: While alerts are being collected, newer ones of this kind must not overtake them
    [Fact]
    public async Task SendAsync_KeepsCollecting_UntilSummaryIsSent()
    {
        // Arrange: The first alerts are sent at 0 minutes. The fourth one is collected at 9 minutes, so the summary is due at 19 minutes.
        var sut = CreateAlerts();
        await SendAsync(sut, Crashed, times: 3);
        _time.Advance(TimeSpan.FromMinutes(9));
        await SendAsync(sut, Crashed, times: 1);

        // Act
        _time.Advance(TimeSpan.FromMinutes(2));
        await SendAsync(sut, Crashed, times: 1);
        var emailsBeforeSummary = (await GetSubjectsAsync(sut)).Count();
        _time.Advance(TimeSpan.FromMinutes(8));
        sut.SendDueSummary();

        // Assert
        Assert.Equal(3, emailsBeforeSummary);
        Assert.Equal([Crashed, Crashed, Crashed, Summary], await GetSubjectsAsync(sut));
        Assert.Contains("- 2 x MAIN SERVICE CRASHED", _emails[3].Message);
    }

    // [C]ROSS-CHECK: If the alerts go on after the summary, they are collected again. After a quiet cooldown, they are sent at once.
    [Fact]
    public async Task SendAsync_CollectsAgainAfterSummary_UntilItIsQuiet()
    {
        // Arrange: The first summary is sent after 10 minutes
        var sut = CreateAlerts();
        await SendAsync(sut, Crashed, times: 4);
        _time.Advance(Cooldown);
        sut.SendDueSummary();

        // Act
        _time.Advance(Cooldown - Tick);
        await SendAsync(sut, Crashed, times: 1);
        var emailsDuringCooldown = (await GetSubjectsAsync(sut)).Count();
        _time.Advance(Cooldown);
        sut.SendDueSummary();
        _time.Advance(Cooldown);
        await SendAsync(sut, Crashed, times: 1);

        // Assert
        Assert.Equal(4, emailsDuringCooldown);
        Assert.Equal([Crashed, Crashed, Crashed, Summary, Summary, Crashed], await GetSubjectsAsync(sut));
    }

    // [R]IGHT: An unstable service no longer floods the inbox. Here, it changes its state 144 times in one hour.
    [Fact]
    public async Task UnstableService_CausesOnlyFewEmails()
    {
        // Arrange
        var sut = CreateAlerts();

        // Act
        for (var second = 0; second < 3600; second += 5)
        {
            if (second % 25 == 0)
                await sut.SendAsync(second % 50 == 0 ? Crashed : Recovered, "");
            sut.SendDueSummary();
            _time.Advance(TimeSpan.FromSeconds(5));
        }

        // Assert
        var subjects = (await GetSubjectsAsync(sut)).ToList();
        Assert.Equal(11, subjects.Count);
        Assert.Equal(5, subjects.Count(s => s == Summary));
    }

    // [B]OUNDARY: With a cooldown of 0, every alert is sent at once
    [Fact]
    public async Task SendAsync_SendsEveryAlertAtOnce_WithoutCooldown()
    {
        // Arrange
        var sut = CreateAlerts(TimeSpan.Zero);

        // Act
        await SendAsync(sut, Crashed, times: 10);
        sut.SendDueSummary();

        // Assert
        Assert.Equal(Enumerable.Repeat(Crashed, 10), await GetSubjectsAsync(sut));
    }

    // [R]IGHT: Every alert is in the log at once, even if its email is sent later
    [Fact]
    public async Task SendAsync_LogsEveryAlert()
    {
        // Arrange
        var sut = CreateAlerts();

        // Act
        await SendAsync(sut, Crashed, times: 5);

        // Assert
        var messages = _logger.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).ToList();
        Assert.Equal(5, messages.Count);
        Assert.Equal("Alert for pair 'TestPair': MAIN SERVICE CRASHED. MAIN SERVICE CRASHED number 5", messages[4]);
    }

    // [R]IGHT: Slow emails do not delay the health checks, and they arrive in the right order
    [Fact]
    public async Task SendAsync_DoesNotWaitForEmails_ButKeepsTheirOrder()
    {
        // Arrange: The first email only arrives when the test allows it
        var firstEmail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("TestPair", Crashed, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()))
            .Returns(async (string _, string subject, string message, IReadOnlyList<string> _, EmailRecipientField _) =>
            {
                await firstEmail.Task;
                _emails.Add((subject, message));
            });
        var sut = CreateAlerts();

        // Act
        var first = sut.SendAsync(Crashed, "");
        var second = sut.SendAsync(Recovered, "");
        await Task.Delay(50); // Enough time for the second email to overtake the first one
        var completedBeforeFirstEmail = (first.IsCompleted, second.IsCompleted, _emails.Count);
        firstEmail.SetResult();

        // Assert
        Assert.Equal((true, true, 0), completedBeforeFirstEmail);
        Assert.Equal([Crashed, Recovered], await GetSubjectsAsync(sut));
    }

    // [R]IGHT: When Warden is stopped, alerts that are still being collected are not lost
    [Fact]
    public async Task FlushAsync_SendsCollectedAlerts()
    {
        // Arrange
        var sut = CreateAlerts();
        await SendAsync(sut, Crashed, times: 5);

        // Act
        await sut.FlushAsync(TimeSpan.FromSeconds(30)).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal([Crashed, Crashed, Crashed, Summary], _emails.Select(email => email.Subject));
        Assert.Contains("- 2 x MAIN SERVICE CRASHED", _emails[3].Message);
    }

    // [B]OUNDARY: Warden waits for its emails, but a mail server that does not answer must not prevent the end
    [Fact]
    public async Task FlushAsync_WaitsForEmails_UntilLimit()
    {
        // Arrange: The mail server does not answer
        SynchronizationContext.SetSynchronizationContext(null);
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("TestPair", Crashed, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()))
            .Returns(new TaskCompletionSource().Task);
        var sut = CreateAlerts();
        await sut.SendAsync(Crashed, "");

        // Act
        var flush = sut.FlushAsync(TimeSpan.FromSeconds(30));
        _time.Advance(TimeSpan.FromSeconds(30) - Tick);
        var completedBeforeLimit = flush.IsCompleted;
        _time.Advance(Tick);
        await flush.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.False(completedBeforeLimit);
        var error = Assert.Single(_logger.Entries, e => e.Level == LogLevel.Error);
        Assert.Equal("Warden has been stopped before all emails for pair 'TestPair' were sent. It tries again after its next start. The log contains all alerts.", error.Message);
    }

    // [I]NVERSE: Without emails, Warden does not wait, and nothing is sent or logged
    [Fact]
    public async Task FlushAsync_DoesNothing_WithoutEmails()
    {
        // Arrange
        var sut = CreateAlerts();

        // Act
        var flush = sut.FlushAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.True(flush.IsCompletedSuccessfully);
        Assert.Empty(await GetSubjectsAsync(sut));
        Assert.Empty(_logger.Entries);
    }

    // [C]ROSS-CHECK: The real notifier reports when it gives up, so the entry that the README describes really appears
    [Fact]
    public async Task SendAsync_LogsError_WhenRealNotifierGivesUp()
    {
        // Arrange
        var notifier = new SmtpEmailNotifier(Options.Create(new MonitorSettings()), NullLogger<SmtpEmailNotifier>.Instance,
            () => throw new IOException("SMTP down"), new ImpatientTimeProvider());
        var sut = new PairAlerts("TestPair", Cooldown, notifier, _outbox, _logger, _time);

        // Act
        await sut.SendAsync(Crashed, "");
        await Wait.UntilAsync(() => _logger.Entries.Any(e => e.Level == LogLevel.Error));

        // Assert
        var error = Assert.Single(_logger.Entries, e => e.Level == LogLevel.Error);
        Assert.StartsWith("Background email send failed for pair 'TestPair'", error.Message);
        Assert.Equal("SMTP down", error.Exception?.Message);
    }

    // [R]IGHT: While the mail server is down, Warden keeps trying. The pauses grow up to 15 minutes.
    [Fact]
    public async Task SendAsync_RetriesFailedEmail_WithGrowingPauses()
    {
        // Arrange
        var attempts = new ConcurrentQueue<double>();
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("TestPair", Crashed, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()))
            .Returns(() =>
            {
                attempts.Enqueue((_time.GetUtcNow() - _time.Start).TotalMinutes);
                return attempts.Count < 8 ? Task.FromException(new IOException("SMTP down")) : Task.CompletedTask;
            });
        var sut = CreateAlerts();

        // Act
        await sut.SendAsync(Crashed, "");
        foreach (var minutes in new[] { 1, 2, 4, 8, 15, 15, 15 })
        {
            await Wait.UntilAsync(() => _time.Waits > 0 && _time.Waits == attempts.Count); // The pause after this attempt has begun
            var attemptsSoFar = attempts.Count;
            _time.Advance(TimeSpan.FromMinutes(minutes) - Tick);
            await Task.Delay(10); // Enough time for an attempt that comes too early
            _time.Advance(Tick);
            await Wait.UntilAsync(() => attempts.Count > attemptsSoFar);
        }

        await sut.PendingEmails.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal([0, 1, 3, 7, 15, 30, 45, 60], attempts);
    }

    // [C]ROSS-CHECK: A new alert does not have to wait for the end of a pause. All emails arrive in the right order,
    // and their times show when the alerts occurred, not when the emails were sent.
    [Fact]
    public async Task SendAsync_RetriesAtOnce_WhenThereIsNewAlert()
    {
        // Arrange
        _isMailServerDown = true;
        var sut = CreateAlerts();
        await sut.SendAsync(Crashed, "first");
        await Wait.UntilAsync(() => _time.Waits == 1);
        _time.Advance(TimeSpan.FromSeconds(30));
        _isMailServerDown = false;

        // Act
        await sut.SendAsync(Recovered, "second");

        // Assert
        Assert.Equal([Crashed, Recovered], await GetSubjectsAsync(sut));
        Assert.Equal(["first", "", "Time: 2026-11-29 18:00:00 +00:00"], _emails[0].Message.Split(Environment.NewLine));
        Assert.Equal(["second", "", "Time: 2026-11-29 18:00:30 +00:00"], _emails[1].Message.Split(Environment.NewLine));
    }

    // [B]OUNDARY: A new alert during a failing attempt must not be missed either. Its pause would only begin afterwards.
    [Fact]
    public async Task SendAsync_RetriesAtOnce_WhenThereIsNewAlertDuringAttempt()
    {
        // Arrange: The first attempt fails when the test allows it
        var firstAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("TestPair", Crashed, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()))
            .Returns(() =>
            {
                _emails.Add((Crashed, ""));
                return Interlocked.Increment(ref attempts) == 1 ? firstAttempt.Task : Task.CompletedTask;
            });
        var sut = CreateAlerts();
        await sut.SendAsync(Crashed, "");
        await Wait.UntilAsync(() => Volatile.Read(ref attempts) == 1);

        // Act
        await sut.SendAsync(Recovered, "");
        firstAttempt.SetException(new IOException("SMTP down"));

        // Assert: The clock has not moved, so there was no pause
        Assert.Equal([Crashed, Crashed, Recovered], await GetSubjectsAsync(sut));
    }

    // [B]OUNDARY: After 24 hours, Warden gives up on an email. The next ones are still sent.
    [Fact]
    public async Task SendAsync_GivesUp_After24Hours()
    {
        // Arrange
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("TestPair", Crashed, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()))
            .ThrowsAsync(new IOException("SMTP down"));
        var sut = CreateAlerts();
        await sut.SendAsync(Crashed, "");
        await Wait.UntilAsync(() => _time.Waits == 1);

        // Act & Assert: An attempt just before the limit leads to another pause, the one after the limit does not
        _time.Advance(TimeSpan.FromHours(24) - Tick);
        await Wait.UntilAsync(() => _time.Waits == 2);
        Assert.False(sut.PendingEmails.IsCompleted);

        _time.Advance(Tick);
        await sut.SendAsync(Recovered, ""); // Causes the next attempt at once
        Assert.Equal([Recovered], await GetSubjectsAsync(sut));
        Assert.Equal(
            "Background email send failed for pair 'TestPair' (MAIN SERVICE CRASHED): SMTP down. It will not be sent again. The log contains all alerts.",
            _logger.Entries.Last(e => e.Level == LogLevel.Error).Message);
    }

    // [E]RROR: If the mail server finally rejects an email, for example as spam, this must not block all further alerts
    [Fact]
    public async Task SendAsync_GivesUpAtOnce_WhenEmailIsRejected()
    {
        // Arrange
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("TestPair", Crashed, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()))
            .ThrowsAsync(new EmailRejectedException("The mail server has rejected the email: spam", new Exception()));
        var sut = CreateAlerts();

        // Act
        await sut.SendAsync(Crashed, "");
        await sut.SendAsync(Recovered, "");

        // Assert
        Assert.Equal([Recovered], await GetSubjectsAsync(sut));
        Assert.Equal(0, _time.Waits);
        Assert.EndsWith("The mail server has rejected the email: spam. It will not be sent again. The log contains all alerts.",
            Assert.Single(_logger.Entries, e => e.Level == LogLevel.Error).Message);
    }

    // [R]IGHT: When Warden is stopped during a pause, it tries to send the email once more
    [Fact]
    public async Task FlushAsync_RetriesAtOnce()
    {
        // Arrange
        _isMailServerDown = true;
        var sut = CreateAlerts();
        await sut.SendAsync(Crashed, "");
        await Wait.UntilAsync(() => _time.Waits == 1);
        _isMailServerDown = false;

        // Act
        await sut.FlushAsync(TimeSpan.FromSeconds(30)).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal([Crashed], _emails.Select(email => email.Subject));
    }

    // [E]RROR: Every failed attempt is logged, but the long stack trace only once for each email
    [Fact]
    public async Task SendAsync_LogsFailedAttempts()
    {
        // Arrange
        _isMailServerDown = true;
        var sut = CreateAlerts();

        // Act
        await sut.SendAsync(Crashed, "");
        await Wait.UntilAsync(() => _time.Waits == 1);
        _time.Advance(TimeSpan.FromMinutes(1));
        await Wait.UntilAsync(() => _time.Waits == 2);

        // Assert
        var errors = _logger.Entries.Where(e => e.Level == LogLevel.Error).ToList();
        Assert.Equal(
            [
                "Background email send failed for pair 'TestPair' (MAIN SERVICE CRASHED): SMTP down. The next attempt is in 1 minutes or with the next alert.",
                "Background email send failed for pair 'TestPair' (MAIN SERVICE CRASHED): SMTP down. The next attempt is in 2 minutes or with the next alert."
            ],
            errors.Select(e => e.Message));
        Assert.Equal([true, false], errors.Select(e => e.Exception is IOException));
    }

    // [R]IGHT: All emails are in the outbox until they have been sent, so a restart cannot lose them
    [Fact]
    public async Task Outbox_ContainsEmails_UntilTheyHaveBeenSent()
    {
        // Arrange
        _isMailServerDown = true;
        var sut = CreateAlerts();

        // Act
        await sut.SendAsync(Crashed, "first");
        await sut.SendAsync(Recovered, "second");
        var whileServerWasDown = _outbox.UnsentEmails;
        _isMailServerDown = false;
        await sut.FlushAsync(TimeSpan.FromSeconds(30)).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert: They are saved exactly as they are sent later
        Assert.Equal([(Crashed, _time.Start), (Recovered, _time.Start)], whileServerWasDown.Select(email => (email.Subject, email.CreatedAt)));
        Assert.Equal(_emails, whileServerWasDown.Select(email => (email.Subject, email.Text)));
        Assert.StartsWith("first", _emails[0].Message);
        Assert.Empty(_outbox.UnsentEmails);
    }

    // [C]ROSS-CHECK: Before an email is sent, it has to be saved together with the state that belongs to it. Otherwise, the saved
    // state could be older than what the admin knows. The monitoring does not wait for this.
    [Fact]
    public async Task SendAsync_SavesEmailAndState_BeforeSending()
    {
        // Arrange: Saving takes until the test allows it
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new ConcurrentQueue<string>();
        var caller = Environment.CurrentManagedThreadId;
        var (isSending, isCallerBlocked) = (true, false);
        var sut = CreateAlerts();
        sut.EmailCreated += () => events.Enqueue($"created, in the outbox: {_outbox.UnsentEmails.Count}");
        _outbox.OnSave = () =>
        {
            isCallerBlocked = isSending && Environment.CurrentManagedThreadId == caller;
            events.Enqueue("saving");
            return saved.Task;
        };
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("TestPair", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()))
            .Returns((string _, string subject, string _, IReadOnlyList<string> _, EmailRecipientField _) => { events.Enqueue(subject); return Task.CompletedTask; });

        // Act
        var send = sut.SendAsync(Crashed, "");
        isSending = false; // Later, the thread pool may also use this thread for saving.
        await send.WaitAsync(TimeSpan.FromSeconds(5));
        await Wait.UntilAsync(() => events.Contains("saving"));
        await Task.Delay(50); // Enough time for sending too early
        string[] beforeSaved = [.. events];
        saved.SetResult();
        await sut.PendingEmails.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(["created, in the outbox: 1", "saving"], beforeSaved);
        Assert.Equal([.. beforeSaved, Crashed], events);
        Assert.False(isCallerBlocked); // A slow disk must not block the thread of the monitoring.
    }

    // [E]RROR: Alerts are more important than saving them. If it fails or takes longer than 10 seconds, they are sent nevertheless.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendAsync_SendsEmail_WhenItCannotBeSaved(bool isDiskHanging)
    {
        // Arrange
        _outbox.OnSave = () => isDiskHanging ? new TaskCompletionSource().Task : throw new IOException("disk full");
        var sut = CreateAlerts();

        // Act
        await sut.SendAsync(Crashed, "");
        if (isDiskHanging)
        {
            await Wait.UntilAsync(() => _time.Waits == 1);
            _time.Advance(TimeSpan.FromSeconds(10) - Tick);
            await Task.Delay(50); // Enough time for sending too early
            Assert.Empty(_emails);
            _time.Advance(Tick);
        }

        // Assert
        Assert.Equal([Crashed], await GetSubjectsAsync(sut));
        var error = Assert.Single(_logger.Entries, entry => entry.Level == LogLevel.Error).Message;
        Assert.StartsWith("An email for pair 'TestPair' is sent, although it and the current state have not been saved (", error);
        Assert.EndsWith("). If Warden is restarted before this works again, first delete all files in its data folder that begin with \"checkpoint\". "
            + "Otherwise, Warden may not report a new outage.", error);
    }

    // [I]NVERSE: Emails that Warden gives up are removed from the outbox. Otherwise, they would be sent after every restart.
    [Fact]
    public async Task Outbox_DoesNotContainRejectedEmails()
    {
        // Arrange: The email is only sent after the test has looked into the outbox
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _outbox.OnSave = () => saved.Task;
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("TestPair", Crashed, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()))
            .ThrowsAsync(new EmailRejectedException("spam", new Exception()));
        var sut = CreateAlerts();

        // Act
        await sut.SendAsync(Crashed, "");
        var atFirst = _outbox.UnsentEmails;
        saved.SetResult();
        await sut.PendingEmails.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Single(atFirst);
        Assert.Empty(_outbox.UnsentEmails);
    }

    // [C]ROSS-CHECK: Collected alerts must not get lost either, for example if Warden crashes. Their summary always names
    // the latest alert. Otherwise, it could report an outage after the restart that is already over.
    [Fact]
    public async Task Outbox_ContainsCurrentSummary_UntilItHasBeenSent()
    {
        // Arrange: The summary only arrives when the test allows it
        var summarySent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _emailNotifierMock.Setup(e => e.SendAlertAsync("TestPair", Summary, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>())).Returns(summarySent.Task);
        var sut = CreateAlerts();
        await SendAsync(sut, Crashed, times: 5);
        await sut.SendAsync(Recovered, "");
        await sut.PendingEmails.WaitAsync(TimeSpan.FromSeconds(5));

        // Act & Assert: Only the summary has not been sent yet
        var summary = Assert.Single(_outbox.UnsentEmails);
        Assert.Equal(Summary, summary.Subject);
        Assert.Contains("- 2 x MAIN SERVICE CRASHED", summary.Text);
        Assert.Contains("The latest alert was SERVICE RECOVERED", summary.Text);

        _time.Advance(Cooldown);
        sut.SendDueSummary();
        Assert.Equal(Summary, Assert.Single(_outbox.UnsentEmails).Subject);

        summarySent.SetResult();
        await sut.PendingEmails.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(_outbox.UnsentEmails);
    }

    // [C]ROSS-CHECK: When something is saved before an email, the summary of the collected alerts must match it. Otherwise, it could
    // arrive after "SERVICE RECOVERED" if Warden crashes now, but still say that the latest alert was an outage. It must not be saved twice either.
    [Fact]
    public async Task Outbox_IsAlwaysUpToDate_WhenItIsSaved()
    {
        // Arrange
        var savedEmails = new ConcurrentQueue<UnsentEmail[]>();
        var sut = CreateAlerts();
        await SendAsync(sut, Crashed, times: 5);
        await sut.PendingEmails.WaitAsync(TimeSpan.FromSeconds(5));
        sut.EmailCreated += () => savedEmails.Enqueue([.. _outbox.UnsentEmails]); // Directly after this, everything is saved.

        // Act
        await sut.SendAsync(Recovered, "");
        await sut.PendingEmails.WaitAsync(TimeSpan.FromSeconds(5));
        _time.Advance(Cooldown);
        sut.SendDueSummary();
        await sut.PendingEmails.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal([$"{Recovered}, {Summary}", Summary], savedEmails.Select(emails => string.Join(", ", emails.Select(email => email.Subject))));
        Assert.All(savedEmails, emails => Assert.Contains("The latest alert was SERVICE RECOVERED", emails.Last().Text));
        Assert.Equal([Crashed, Crashed, Crashed, Recovered, Summary], _emails.Select(email => email.Subject));
        Assert.Empty(_outbox.UnsentEmails);
    }

    // [E]RROR: An unexpected error after an email has been sent must not stop all further emails
    [Fact]
    public async Task SendAsync_SendsNextEmail_AfterAnUnexpectedError()
    {
        // Arrange
        var sut = CreateAlerts();
        _outbox.OnUpdate = () =>
        {
            if (_outbox.UnsentEmails.Count == 0)
                throw new InvalidOperationException("outbox bug"); // Only in the background
        };

        // Act
        await sut.SendAsync(Crashed, "");
        await Wait.UntilAsync(() => sut.PendingEmails.IsFaulted);
        await sut.SendAsync(Recovered, "");
        await Wait.UntilAsync(() => sut.PendingEmails.IsFaulted);

        // Assert
        Assert.Equal([Crashed, Recovered], _emails.Select(email => email.Subject));
    }

    // [R]IGHT: After a restart, the old emails arrive first, exactly as they were written.
    // Until then, they still count as unsent, because Warden may be restarted again.
    [Fact]
    public async Task Resend_SendsOldEmails_BeforeNewOnes()
    {
        // Arrange
        _isMailServerDown = true;
        var sut = CreateAlerts();
        var updates = new ConcurrentQueue<IReadOnlyList<UnsentEmail>>();
        _outbox.OnUpdate = () => updates.Enqueue(_outbox.UnsentEmails);
        UnsentEmail[] oldEmails = [new(Crashed, "old text", _time.Start - TimeSpan.FromHours(2)), new(Summary, "old summary", _time.Start - TimeSpan.FromHours(1))];

        // Act
        sut.Resend(oldEmails);
        await sut.SendAsync(Recovered, "new");
        _isMailServerDown = false;
        await sut.FlushAsync(TimeSpan.FromSeconds(30)).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert: All old emails are in the outbox from the beginning. Otherwise, some of them could get lost if Warden crashed now.
        Assert.Equal(oldEmails, updates.First());
        Assert.Equal([(Crashed, "old text"), (Summary, "old summary")], _emails.Take(2));
        Assert.Equal(Recovered, Assert.Single(_emails.Skip(2)).Subject);
        Assert.Empty(_outbox.UnsentEmails);
    }

    // [I]NVERSE: The old emails come from the saved state, so they can be sent at once. If they were saved again and this failed,
    // the saved state would be deleted, although it is correct. There is no new email either, so the state stays as it is.
    [Fact]
    public async Task Resend_DoesNotSaveAnything()
    {
        // Arrange
        var events = new ConcurrentQueue<string>();
        _outbox.OnSave = () =>
        {
            events.Enqueue("saved");
            return Task.CompletedTask;
        };
        var sut = CreateAlerts();
        sut.EmailCreated += () => events.Enqueue("created");

        // Act
        sut.Resend([new(Crashed, "", _time.Start), new(Recovered, "", _time.Start)]);

        // Assert
        Assert.Equal([Crashed, Recovered], await GetSubjectsAsync(sut));
        Assert.Empty(events);
    }

    // [B]OUNDARY: The 24 hours also include the time before the restart. After that, the email would be out of date.
    [Fact]
    public async Task Resend_OnlySendsEmails_WithinTheirFirst24Hours()
    {
        // Arrange
        var sut = CreateAlerts();

        // Act
        sut.Resend([new("too old", "", _time.Start - TimeSpan.FromHours(24)), new("still relevant", "", _time.Start - TimeSpan.FromHours(24) + Tick)]);

        // Assert
        Assert.Equal(["still relevant"], await GetSubjectsAsync(sut));
        Assert.Empty(_outbox.UnsentEmails);
        Assert.Equal((LogLevel.Warning, "An email for pair 'TestPair' could not be sent within 24 hours, so it is not sent any more: too old (2026-11-28 18:00:00Z)"),
            Assert.Single(_logger.Entries.Select(entry => (entry.Level, entry.Message))));
    }

    // [B]OUNDARY: If all old emails are out of date, they must not stay in the outbox
    [Fact]
    public void Resend_ClearsOutbox_WhenAllEmailsAreTooOld()
    {
        // Arrange
        UnsentEmail[] emails = [new("too old", "", _time.Start - TimeSpan.FromDays(3))];
        _outbox.Update("TestPair", emails);
        var sut = CreateAlerts();

        // Act
        sut.Resend(emails);

        // Assert
        Assert.Empty(_outbox.UnsentEmails);
        Assert.True(sut.PendingEmails.IsCompletedSuccessfully);
    }

    // [B]OUNDARY: While Warden is running, the 24 hours do not depend on the clock of the computer. If it was set back
    // before a restart, an email seems to come from the future. Then, the 24 hours begin with the restart.
    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task Emails_AreKeptFor24Hours_EvenIfTheClockIsChanged(int hoursInTheFuture)
    {
        // Arrange
        _isMailServerDown = true;
        var clock = new ChangedClock(_time);
        var sut = new PairAlerts("TestPair", Cooldown, _emailNotifierMock.Object, _outbox, _logger, clock);

        // Act
        sut.Resend([new UnsentEmail(Crashed, "", _time.Start + TimeSpan.FromHours(hoursInTheFuture))]);
        clock.Change = TimeSpan.FromDays(60);

        // Assert
        Assert.Equal(TimeSpan.FromHours(24), await GetTimeUntilWardenGivesUpAsync(sut));
    }

    // [B]OUNDARY: If an old email still cannot be sent, Warden gives up after 24 hours in total
    [Fact]
    public async Task Resend_GivesUp_After24HoursInTotal()
    {
        // Arrange
        _isMailServerDown = true;
        var sut = CreateAlerts();

        // Act
        sut.Resend([new UnsentEmail(Crashed, "", _time.Start - TimeSpan.FromHours(23))]);

        // Assert
        Assert.Equal(TimeSpan.FromHours(1), await GetTimeUntilWardenGivesUpAsync(sut));
        Assert.Contains("It will not be sent again.", _logger.Entries.Last().Message);
        Assert.Empty(_outbox.UnsentEmails);
    }

    // [R]IGHT: A pair that is removed and added again begins from the start, so its next alerts are sent at once.
    // Otherwise, a new outage could wait for the end of the old cooldown.
    [Fact]
    public async Task BeginAgain_SendsNextAlertsAtOnce()
    {
        // Arrange
        var alerts = CreateAlerts();
        await SendAsync(alerts, Crashed, times: 3);
        await alerts.FlushAsync(TimeSpan.FromSeconds(5));

        // Act
        alerts.BeginAgain();
        await SendAsync(alerts, Crashed, times: 3);

        // Assert
        Assert.Equal(Enumerable.Repeat(Crashed, 6), await GetSubjectsAsync(alerts));
    }

    // [C]ROSS-CHECK: Without beginning again, the fourth alert within the cooldown is collected
    [Fact]
    public async Task WithoutBeginAgain_FourthAlertIsCollected()
    {
        // Arrange
        var alerts = CreateAlerts();
        await SendAsync(alerts, Crashed, times: 3);
        await alerts.FlushAsync(TimeSpan.FromSeconds(5));

        // Act
        await SendAsync(alerts, Crashed, times: 1);

        // Assert
        Assert.Equal(Enumerable.Repeat(Crashed, 3), await GetSubjectsAsync(alerts));
    }

    // [R]IGHT: With the emails of the pair turned off, an alert is only logged. Nothing waits in the outbox.
    [Fact]
    public async Task SendAsync_OnlyLogsAlert_WhenEmailsAreTurnedOff()
    {
        // Arrange
        var sut = CreateAlerts();
        sut.GetSettings = () => new MonitorPairConfig { Name = "TestPair", SendEmails = false };

        // Act
        await SendAsync(sut, Crashed, times: 5);
        sut.SendDueSummary();

        // Assert
        Assert.Empty(await GetSubjectsAsync(sut));
        Assert.Empty(_outbox.UnsentEmails);
        Assert.Equal(5, _logger.Entries.Count(entry => entry.Level == LogLevel.Warning && entry.Message.StartsWith("Alert for pair 'TestPair'", StringComparison.Ordinal)));
        Assert.Equal(5, _logger.Entries.Count(entry => entry.Message == "The emails of pair 'TestPair' are turned off, so this alert is only logged."));
    }

    // [R]IGHT: Every attempt to send uses the current emails of the pair. An email that is still waiting goes to a corrected address,
    // and the change ends its pause at once.
    [Fact]
    public async Task SendAsync_UsesCurrentEmails_AtEveryAttempt()
    {
        // Arrange
        var attempts = new ConcurrentQueue<string>();
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("TestPair", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()))
            .Returns((string _, string _, string _, IReadOnlyList<string> to, EmailRecipientField _) =>
            {
                attempts.Enqueue(string.Join(",", to));
                return to.Contains("typo@example.com") ? Task.FromException(new IOException("rejected")) : Task.CompletedTask;
            });
        var settings = new MonitorPairConfig { Name = "TestPair", EmailRecipients = ["typo@example.com"] };
        var sut = CreateAlerts();
        sut.GetSettings = () => settings;
        sut.UseChangedSettings();

        // Act
        await sut.SendAsync(Crashed, "first");
        await Wait.UntilAsync(() => _time.Waits == 1); // The first attempt has failed.
        settings = settings.WithEmails(sendEmails: true, ["ops@example.com", "dev@example.com"]);
        sut.UseChangedSettings();
        await sut.PendingEmails.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(["typo@example.com", "ops@example.com,dev@example.com"], attempts);
        Assert.Equal(_time.Start, _time.GetUtcNow()); // It did not wait for the pause.
    }

    // [E]RROR: An email that is waiting for the mail server is not sent after the emails of the pair were turned off
    [Fact]
    public async Task WaitingEmail_IsNotSent_AfterEmailsWereTurnedOff()
    {
        // Arrange
        _isMailServerDown = true;
        var settings = new MonitorPairConfig { Name = "TestPair" };
        var sut = CreateAlerts();
        sut.GetSettings = () => settings;
        sut.UseChangedSettings();
        await sut.SendAsync(Crashed, "text");
        await Wait.UntilAsync(() => _time.Waits == 1);
        _isMailServerDown = false;

        // Act
        settings = settings.WithEmails(sendEmails: false, []);
        sut.UseChangedSettings();
        await sut.PendingEmails.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Empty(_emails);
        Assert.Empty(_outbox.UnsentEmails);
    }

    // [B]OUNDARY: Without a change, nothing is tried again before the pause is over
    [Fact]
    public async Task UseChangedSettings_DoesNotEndPause_WithoutChange()
    {
        // Arrange
        _isMailServerDown = true;
        var settings = new MonitorPairConfig { Name = "TestPair" };
        var sut = CreateAlerts();
        sut.GetSettings = () => settings;
        sut.UseChangedSettings();
        await sut.SendAsync(Crashed, "text");
        await Wait.UntilAsync(() => _time.Waits == 1);

        // Act
        sut.UseChangedSettings();
        await Task.Delay(100);

        // Assert
        Assert.False(sut.PendingEmails.IsCompleted);
        _emailNotifierMock.Verify(e => e.SendAlertAsync("TestPair", Crashed, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()), Times.Once);
    }

    // [B]OUNDARY: Without settings, for example for the last emails of a removed pair, an email goes to Smtp:ToEmail
    [Fact]
    public async Task SendAsync_SendsToDefaultAddress_WithoutSettings()
    {
        // Arrange
        var sut = CreateAlerts();

        // Act
        await sut.SendAsync(Crashed, "text");
        await sut.PendingEmails;

        // Assert
        _emailNotifierMock.Verify(e => e.SendAlertAsync("TestPair", Crashed, It.IsAny<string>(), It.Is<IReadOnlyList<string>>(to => to.Count == 0), EmailRecipientField.To), Times.Once);
    }

    // [R]IGHT: Each email says whether its recipients see each other, as the pair says
    [Theory]
    [InlineData(EmailRecipientField.To)]
    [InlineData(EmailRecipientField.Bcc)]
    public async Task SendAsync_UsesRecipientFieldOfThePair(EmailRecipientField field)
    {
        // Arrange
        var settings = new MonitorPairConfig { Name = "TestPair", EmailRecipients = ["ops@example.com", "dev@example.com"], EmailRecipientField = field };
        var sut = CreateAlerts();
        sut.GetSettings = () => settings;
        sut.UseChangedSettings();

        // Act
        await sut.SendAsync(Crashed, "text");
        await sut.PendingEmails;

        // Assert
        _emailNotifierMock.Verify(e => e.SendAlertAsync("TestPair", Crashed, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), field), Times.Once);
    }

    // [E]RROR: Turning the emails off also stops the emails that are collected, for example the summary of repeated alerts
    [Fact]
    public async Task SendDueSummary_SendsNothing_AfterEmailsWereTurnedOff()
    {
        // Arrange: Three alerts are sent at once, three more are collected for the summary.
        var settings = new MonitorPairConfig { Name = "TestPair" };
        var sut = CreateAlerts();
        sut.GetSettings = () => settings;
        await SendAsync(sut, Crashed, times: 6);
        await sut.PendingEmails;
        settings = settings.WithEmails(sendEmails: false, []);

        // Act
        _time.Advance(Cooldown);
        sut.SendDueSummary();
        await sut.FlushAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal([Crashed, Crashed, Crashed], await GetSubjectsAsync(sut));
        Assert.Empty(_outbox.UnsentEmails);
        Assert.Contains(_logger.Entries, entry => entry.Message == "The emails of pair 'TestPair' are turned off, so the email \"REPEATED ALERTS\" is not sent.");
    }
}
