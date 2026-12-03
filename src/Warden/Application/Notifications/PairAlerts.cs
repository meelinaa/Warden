namespace Warden.Application.Notifications;

/// <summary>
/// Sends the alerts of a pair by email, in the background and in the right order. If the mail server is down,
/// Warden keeps trying for 24 hours. If an alert is repeated too often, further ones are collected and sent together,
/// so an unstable service cannot flood the inbox. <see cref="UnsentEmailsChanged"/> makes it possible to save the emails,
/// so a restart of Warden cannot lose them.
/// This class is not thread-safe. Only the monitoring loop of the pair may use it.
/// </summary>
public class PairAlerts(string pairName, TimeSpan cooldown, IEmailNotifier emailNotifier, ILogger logger, TimeProvider timeProvider)
{
    /// <summary>
    /// How many alerts of the same kind are sent at once during a cooldown. Short series are therefore not delayed,
    /// for example when a service crashes again shortly after its recovery.
    /// </summary>
    private const int MaxImmediateAlerts = 3;

    private const string SummarySubject = "REPEATED ALERTS";

    private static readonly TimeSpan MaxRetryTime = TimeSpan.FromHours(24);
    private static readonly TimeSpan MaxRetryPause = TimeSpan.FromMinutes(15);

    private readonly Dictionary<string, (long CooldownStart, int Count)> _immediateAlerts = [];
    private readonly List<Alert> _collectedAlerts = [];
    private readonly Lock _unsentEmailsLock = new(); // They are also changed in the background.
    private readonly List<UnsentEmail> _unsentEmails = [];
    private UnsentEmail? _unsentSummary; // Only until the summary is sent
    private Alert? _latestAlert;
    private TaskCompletionSource _retryNow = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Reports all emails that have not been sent, whenever they change. If there are collected alerts, this also contains
    /// their summary. The handlers are called one after another, but also in the background.
    /// </summary>
    public event Action<IReadOnlyList<UnsentEmail>>? UnsentEmailsChanged;

    /// <summary>
    /// Completes when all emails so far have been sent, or when Warden has given up on them.
    /// </summary>
    internal Task PendingEmails { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Logs the alert and sends it by email, or collects it if it was repeated too often.
    /// Does not wait for the email, so the next health checks are not delayed.
    /// </summary>
    public Task SendAsync(string subject, string message)
    {
        logger.LogWarning("Alert for pair '{PairName}': {Subject}. {Message}", pairName, subject, message);
        _latestAlert = new Alert(subject, message, timeProvider.GetTimestamp(), timeProvider.GetLocalNow());

        // Once alerts of this kind are collected, the next ones must not overtake them.
        if (_collectedAlerts.Any(alert => alert.Subject == subject) || !TryUseImmediateAlert(subject))
            _collectedAlerts.Add(_latestAlert);
        else
            SendEmail(subject, message);

        // The summary names the latest alert, so every alert changes it.
        if (_collectedAlerts.Count > 0)
            ChangeUnsentEmails(() => _unsentSummary = CreateEmail(SummarySubject, CreateSummary()));

        return Task.CompletedTask;
    }

    /// <summary>
    /// Sends emails that Warden could not send before its restart, unless they are too old. Has to be called before all other alerts.
    /// </summary>
    public void Resend(IEnumerable<UnsentEmail> emails)
    {
        foreach (UnsentEmail email in emails.Where(email => !IsTooOld(email)))
            SendInBackground(email);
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
    /// Has to be called when Warden is stopped. Otherwise, these alerts would be lost.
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
        ChangeUnsentEmails(() => _unsentSummary = null);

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
        SendInBackground(CreateEmail(subject, message));
    }

    /// <summary>
    /// Creates an email with the current time, because it may be delayed.
    /// </summary>
    private UnsentEmail CreateEmail(string subject, string message) => new(subject,
        $"{message}{Environment.NewLine}{Environment.NewLine}Time: {timeProvider.GetLocalNow():yyyy-MM-dd HH:mm:ss zzz}", timeProvider.GetUtcNow());

    /// <summary>
    /// Sends an email in the background, after all previous ones.
    /// </summary>
    private void SendInBackground(UnsentEmail email)
    {
        ChangeUnsentEmails(() => _unsentEmails.Add(email));

        Task previousEmails = PendingEmails;
        PendingEmails = Task.Run(async () =>
        {
            // Normally, there are no errors, because all of them are logged. An unexpected one must not stop all further emails.
            await previousEmails.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await SendWithRetriesAsync(email);
            ChangeUnsentEmails(() => _unsentEmails.RemoveAll(unsent => ReferenceEquals(unsent, email)));
        });
    }

    /// <summary>
    /// Changes the unsent emails and reports them. The lock also makes sure that the last report is always up to date.
    /// </summary>
    private void ChangeUnsentEmails(Action change)
    {
        lock (_unsentEmailsLock)
        {
            change();
            UnsentEmailsChanged?.Invoke(_unsentSummary is null ? [.. _unsentEmails] : [.. _unsentEmails, _unsentSummary]);
        }
    }

    private bool IsTooOld(UnsentEmail email) => timeProvider.GetUtcNow() - email.CreatedAt >= MaxRetryTime;

    /// <summary>
    /// Sends an email. The notifier itself only bridges a short problem. If it gives up, for example because
    /// the mail server is being updated, the email is sent again later, with growing pauses.
    /// </summary>
    private async Task SendWithRetriesAsync(UnsentEmail email)
    {
        for (int attempt = 1; ; attempt++)
        {
            Task retryNow = Volatile.Read(ref _retryNow).Task; // Before the attempt, so a request during the attempt is not missed.
            try
            {
                await emailNotifier.SendAlertAsync(pairName, email.Subject, email.Text);
                return;
            }
            catch (Exception ex)
            {
                bool givesUp = ex is EmailRejectedException || IsTooOld(email);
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
