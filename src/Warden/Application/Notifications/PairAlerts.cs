namespace Warden.Application.Notifications;

/// <summary>
/// Sends the alerts of a pair by email, in the background and in the right order. If an alert is repeated too often,
/// further ones are collected and sent together, so an unstable service cannot flood the inbox.
/// This class is not thread-safe. Only the monitoring loop of the pair may use it.
/// </summary>
public class PairAlerts(string pairName, TimeSpan cooldown, IEmailNotifier emailNotifier, ILogger logger, TimeProvider timeProvider)
{
    /// <summary>
    /// How many alerts of the same kind are sent at once during a cooldown. Short series are therefore not delayed,
    /// for example when a service crashes again shortly after its recovery.
    /// </summary>
    private const int MaxImmediateAlerts = 3;

    private readonly Dictionary<string, (long CooldownStart, int Count)> _immediateAlerts = [];
    private readonly List<Alert> _collectedAlerts = [];
    private Alert? _latestAlert;

    /// <summary>
    /// Completes when all emails so far have been sent or have failed.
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

        return Task.CompletedTask;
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
    /// Sends the collected alerts at once and waits until all emails have been sent or have failed, but not longer than the limit.
    /// Has to be called when Warden is stopped. Otherwise, these alerts would be lost.
    /// </summary>
    public async Task FlushAsync(TimeSpan limit)
    {
        if (_collectedAlerts.Count > 0)
            SendSummary();

        try
        {
            await PendingEmails.WaitAsync(limit, timeProvider);
        }
        catch (TimeoutException)
        {
            logger.LogError("Warden has been stopped before all emails for pair '{PairName}' were sent. The log contains all alerts.", pairName);
        }
    }

    private void SendSummary()
    {
        SendEmail("REPEATED ALERTS", CreateSummary());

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

    /// <summary>
    /// Sends an email in the background, after all previous ones.
    /// </summary>
    private void SendEmail(string subject, string message)
    {
        Task previousEmails = PendingEmails;
        PendingEmails = Task.Run(async () =>
        {
            await previousEmails; // Never fails, because all errors are logged below.
            try
            {
                await emailNotifier.SendAlertAsync(pairName, subject, message);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Background email send failed for pair '{PairName}'", pairName);
            }
        });
    }

    private sealed record Alert(string Subject, string Message, long Timestamp, DateTimeOffset Time);
}
