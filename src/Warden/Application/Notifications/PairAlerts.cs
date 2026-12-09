using Warden.Application.Configuration;

namespace Warden.Application.Notifications;

/// <summary>
/// Sends the alerts of a pair by email, in the background and in the right order. If the mail server is down,
/// Warden keeps trying for 24 hours. If an alert is repeated too often, further ones are collected and sent together,
/// so an unstable service cannot flood the inbox. Until they have been sent, all emails are in the outbox,
/// so a restart of Warden cannot lose them.
/// This class is not thread-safe. Only the monitoring loop of the pair may use it.
/// </summary>
public class PairAlerts(string pairName, TimeSpan cooldown, IEmailNotifier emailNotifier, IEmailOutbox outbox, ILogger logger, TimeProvider timeProvider)
{
    /// <summary>
    /// How many alerts of the same kind are sent at once during a cooldown. Short series are therefore not delayed,
    /// for example when a service crashes again shortly after its recovery.
    /// </summary>
    private const int MaxImmediateAlerts = 3;

    private const string SummarySubject = "REPEATED ALERTS";

    private static readonly TimeSpan MaxRetryTime = TimeSpan.FromHours(24);
    private static readonly TimeSpan MaxRetryPause = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How long an email waits until it has been saved. A disk that does not answer must not prevent any alerts.
    /// </summary>
    private static readonly TimeSpan MaxSaveTime = TimeSpan.FromSeconds(10);

    private readonly Dictionary<string, (long CooldownStart, int Count)> _immediateAlerts = [];
    private readonly List<Alert> _collectedAlerts = [];
    private readonly Lock _outboxLock = new(); // It is also changed in the background.
    private readonly List<UnsentEmail> _unsentEmails = [];
    private UnsentEmail? _unsentSummary; // Only until the summary is sent
    private Alert? _latestAlert;
    private Func<MonitorPairConfig>? _getSettings;
    private MonitorPairConfig? _lastSettings; // When the settings were last compared, to notice a change
    private TaskCompletionSource _retryNow = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Is raised when a new email is in the outbox, but has not been saved or sent yet. Now is the time to update
    /// the state that belongs to it, so both are saved together.
    /// </summary>
    public event Action? EmailCreated;

    /// <summary>
    /// Completes when all emails so far have been sent, or when Warden has given up on them.
    /// </summary>
    internal Task PendingEmails { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Returns the current settings of the pair. Its emails can be changed while it is monitored, so they are read for every alert
    /// and every attempt to send an email. A waiting email is therefore not sent after the emails were turned off, and it goes
    /// to a corrected address. Without it, every email is sent to Smtp:ToEmail. Emails are sent in the background, so they read it there.
    /// </summary>
    public Func<MonitorPairConfig>? GetSettings
    {
        get => Volatile.Read(ref _getSettings);
        set => Volatile.Write(ref _getSettings, value);
    }

    /// <summary>
    /// Logs the alert and sends it by email, or collects it if it was repeated too often. If the emails of the pair are turned off,
    /// the alert is only logged. Does not wait for the email, so the next health checks are not delayed.
    /// </summary>
    public Task SendAsync(string subject, string message)
    {
        logger.LogWarning("Alert for pair '{PairName}': {Subject}. {Message}", pairName, subject, message);
        _latestAlert = new Alert(subject, message, timeProvider.GetTimestamp(), timeProvider.GetLocalNow()); // A later summary names the current state.
        if (GetSettings?.Invoke() is { SendEmails: false })
        {
            logger.LogInformation("The emails of pair '{PairName}' are turned off, so this alert is only logged.", pairName);
            return Task.CompletedTask;
        }

        // Once alerts of this kind are collected, the next ones must not overtake them.
        bool isCollected = _collectedAlerts.Any(alert => alert.Subject == subject) || !TryUseImmediateAlert(subject);
        if (isCollected)
            _collectedAlerts.Add(_latestAlert);

        // The summary names the latest alert, so every alert changes it. This must come first, because it is saved together with the email.
        if (_collectedAlerts.Count > 0)
        {
            UnsentEmail summary = CreateEmail(SummarySubject, CreateSummary());
            ChangeOutbox(() => _unsentSummary = summary);
        }

        if (!isCollected)
            SendEmail(subject, message);

        return Task.CompletedTask;
    }

    /// <summary>
    /// Sends emails that Warden could not send before its restart, unless they are too old. Has to be called before all other alerts.
    /// The emails and the state that belongs to them have already been saved, so they can be sent at once.
    /// </summary>
    public void Resend(IReadOnlyList<UnsentEmail> emails)
    {
        foreach (UnsentEmail email in emails.Where(email => GetAge(email) >= MaxRetryTime))
        {
            logger.LogWarning("An email for pair '{PairName}' could not be sent within 24 hours, so it is not sent any more: {Subject} ({CreatedAt:u})",
                pairName, email.Subject, email.CreatedAt);
        }

        // All emails at once, because Warden could crash in between. This also removes the ones that are too old.
        UnsentEmail[] currentEmails = [.. emails.Where(email => GetAge(email) < MaxRetryTime)];
        ChangeOutbox(() => _unsentEmails.AddRange(currentEmails));

        foreach (UnsentEmail email in currentEmails)
            SendInBackground(email, saved: Task.CompletedTask);
    }

    /// <summary>
    /// Begins from the start like a new pair, so the next alerts are sent at once. Has to be called when a removed pair is added again.
    /// Emails that are still being sent are not affected. After <see cref="FlushAsync"/>, no alerts are collected any more.
    /// </summary>
    public void BeginAgain() => _immediateAlerts.Clear();

    /// <summary>
    /// If the emails of the pair have been changed, waiting emails are tried again at once, for example with a corrected address.
    /// Has to be called regularly.
    /// </summary>
    public void UseChangedSettings()
    {
        MonitorPairConfig? settings = GetSettings?.Invoke();
        if (ReferenceEquals(settings, _lastSettings))
            return;

        _lastSettings = settings;
        EndRetryPause();
    }

    /// <summary>
    /// Sends the collected alerts together once the cooldown has passed. Has to be called regularly.
    /// </summary>
    public void SendDueSummary()
    {
        if (_collectedAlerts.Count > 0 && timeProvider.GetElapsedTime(_collectedAlerts[0].Timestamp) >= cooldown)
            SendSummary();
    }

    /// <summary>
    /// Sends all collected and failed alerts at once and waits for these emails, but not longer than the limit.
    /// Has to be called when Warden is stopped. Otherwise, these alerts would only be sent after its next start.
    /// </summary>
    public async Task FlushAsync(TimeSpan limit)
    {
        EndRetryPause();

        if (_collectedAlerts.Count > 0)
            SendSummary();

        try
        {
            await PendingEmails.WaitAsync(limit, timeProvider);
        }
        catch (TimeoutException)
        {
            logger.LogError("Warden has been stopped before all emails for pair '{PairName}' were sent. It tries again after its next start. The log contains all alerts.", pairName);
        }
    }

    private void SendSummary()
    {
        SendEmail(SummarySubject, CreateSummary());

        // If these alerts go on, they are collected again instead of being sent at once.
        foreach (string subject in _collectedAlerts.Select(alert => alert.Subject).Distinct())
            _immediateAlerts[subject] = (timeProvider.GetTimestamp(), MaxImmediateAlerts);

        _collectedAlerts.Clear();
    }

    /// <summary>
    /// Returns true and counts the alert if it may still be sent at once during the current cooldown.
    /// </summary>
    private bool TryUseImmediateAlert(string subject)
    {
        bool isCoolingDown = _immediateAlerts.TryGetValue(subject, out (long CooldownStart, int Count) alerts)
            && timeProvider.GetElapsedTime(alerts.CooldownStart) < cooldown;
        if (!isCoolingDown)
            alerts = (timeProvider.GetTimestamp(), 0);

        if (alerts.Count >= MaxImmediateAlerts)
            return false;

        _immediateAlerts[subject] = (alerts.CooldownStart, alerts.Count + 1);
        return true;
    }

    private string CreateSummary()
    {
        // The latest alert may already have been sent, but it is the one that shows the current state.
        string[] lines =
        [
            $"These alerts for {pairName} were repeated so often that they are sent together (since {_collectedAlerts[0].Time:yyyy-MM-dd HH:mm:ss zzz}):",
            .. _collectedAlerts.GroupBy(alert => alert.Subject).Select(group => $"- {group.Count()} x {group.Key}"),
            "",
            $"The latest alert was {_latestAlert!.Subject} at {_latestAlert.Time:yyyy-MM-dd HH:mm:ss zzz}:",
            _latestAlert.Message,
            "",
            "All alerts are also in the log."
        ];
        return string.Join(Environment.NewLine, lines);
    }

    private void SendEmail(string subject, string message)
    {
        // The mail server may be available again, so the previous emails should not have to wait.
        // This must come first. Otherwise, it could also end the pause of the new email, if that fails very quickly.
        EndRetryPause();

        UnsentEmail email = CreateEmail(subject, message);
        ChangeOutbox(() =>
        {
            _unsentEmails.Add(email);
            if (subject == SummarySubject)
                _unsentSummary = null; // From now on, it is a normal email.
        });

        EmailCreated?.Invoke();
        SendInBackground(email, saved: Task.Run(SaveOutboxAsync));
    }

    /// <summary>
    /// Creates an email with the current time, because it may be delayed.
    /// </summary>
    private UnsentEmail CreateEmail(string subject, string message) => new(subject,
        $"{message}{Environment.NewLine}{Environment.NewLine}Time: {timeProvider.GetLocalNow():yyyy-MM-dd HH:mm:ss zzz}", timeProvider.GetUtcNow());

    /// <summary>
    /// Sends an email in the background, after all previous ones and after it has been saved together with the current state.
    /// </summary>
    private void SendInBackground(UnsentEmail email, Task saved)
    {
        // While Warden is running, it does not matter if someone changes the clock of the computer.
        TimeSpan remainingTime = MaxRetryTime - GetAge(email);
        long startedAt = timeProvider.GetTimestamp();

        Task previousEmails = PendingEmails;
        PendingEmails = Task.Run(async () =>
        {
            // Normally, there are no errors, because all of them are logged. An unexpected one must not stop all further emails.
            await previousEmails.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await saved;
            await SendWithRetriesAsync(email, () => timeProvider.GetElapsedTime(startedAt) >= remainingTime);
            ChangeOutbox(() => _unsentEmails.RemoveAll(unsent => ReferenceEquals(unsent, email)));
        });
    }

    /// <summary>
    /// Saves the outbox. If this fails or takes too long, the email is sent nevertheless.
    /// </summary>
    private async Task SaveOutboxAsync()
    {
        try
        {
            await outbox.SaveBeforeSendingAsync().WaitAsync(MaxSaveTime, timeProvider);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An email for pair '{PairName}' is sent, although it and the current state have not been saved ({Error}). If Warden is restarted "
                + "before this works again, first delete all files in its data folder that begin with \"checkpoint\". Otherwise, Warden may not report a new outage.",
                pairName, ex.Message);
        }
    }

    /// <summary>
    /// Changes the unsent emails and updates the outbox. Because of the lock, the last update is always the newest one.
    /// If there are collected alerts, their summary is also in the outbox. The change should be as short as possible.
    /// </summary>
    private void ChangeOutbox(Action change)
    {
        lock (_outboxLock)
        {
            change();
            outbox.Update(pairName, _unsentSummary is null ? [.. _unsentEmails] : [.. _unsentEmails, _unsentSummary]);
        }
    }

    /// <summary>
    /// Returns the age of the email. If the clock was set back since then, the email seems to come from the future.
    /// </summary>
    private TimeSpan GetAge(UnsentEmail email)
    {
        TimeSpan age = timeProvider.GetUtcNow() - email.CreatedAt;
        return age > TimeSpan.Zero ? age : TimeSpan.Zero;
    }

    /// <summary>
    /// Sends an email. The notifier itself only bridges a short problem. If it gives up, for example because
    /// the mail server is being updated, the email is sent again later, with growing pauses. Every attempt uses the current emails of the pair.
    /// </summary>
    private async Task SendWithRetriesAsync(UnsentEmail email, Func<bool> isTimeUp)
    {
        for (int attempt = 1; ; attempt++)
        {
            Task retryNow = Volatile.Read(ref _retryNow).Task; // Before the attempt, so a request during the attempt is not missed.
            MonitorPairConfig? settings = GetSettings?.Invoke();
            if (settings is { SendEmails: false })
            {
                logger.LogInformation("The emails of pair '{PairName}' are turned off, so the email \"{Subject}\" is not sent.", pairName, email.Subject);
                return;
            }

            try
            {
                await emailNotifier.SendAlertAsync(pairName, email.Subject, email.Text, settings?.EmailRecipients ?? [],
                    settings?.EmailRecipientField ?? EmailRecipientField.To);
                return;
            }
            catch (Exception ex)
            {
                bool givesUp = ex is EmailRejectedException || isTimeUp();
                TimeSpan pause = TimeSpan.FromMinutes(Math.Min(MaxRetryPause.TotalMinutes, Math.Pow(2, attempt - 1)));
                string nextStep = givesUp
                    ? "It will not be sent again. The log contains all alerts."
                    : $"The next attempt is in {pause.TotalMinutes} minutes or with the next alert.";

                // The stack trace is always the same, so it is only logged once.
                logger.LogError(attempt == 1 ? ex : null, "Background email send failed for pair '{PairName}' ({Subject}): {Error}. {NextStep}",
                    pairName, email.Subject, ex.Message.TrimEnd('.'), nextStep);

                if (givesUp)
                    return;

                await retryNow.WaitAsync(pause, timeProvider).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private void EndRetryPause()
        => Interlocked.Exchange(ref _retryNow, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult();

    private sealed record Alert(string Subject, string Message, long Timestamp, DateTimeOffset Time);
}
