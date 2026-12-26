namespace Warden.Domain.StateMachine;

/// <summary>
/// Decides when the admin is reminded of a maintenance: always 24 hours after the last report. While Warden is running,
/// it does not matter if someone changes the clock of the computer. After a restart, the time before it counts as well.
/// </summary>
internal sealed class MaintenanceReminder(TimeProvider timeProvider)
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    private TimeSpan _timeBeforeRestart;
    private long _startedAt;

    /// <summary>
    /// When the admin was last informed that the maintenance is active.
    /// </summary>
    public DateTimeOffset LastReportAt { get; private set; }

    public bool IsDue => _timeBeforeRestart + timeProvider.GetElapsedTime(_startedAt) >= Interval;

    public void RegisterReport() => Continue(timeProvider.GetUtcNow());

    /// <summary>
    /// Continues after a restart of Warden.
    /// </summary>
    public void Continue(DateTimeOffset lastReportAt)
    {
        // If the clock was set back in the meantime, the last report seems to be in the future, so it counts as a report from now.
        // Otherwise, there would be no reminder until that time if Warden is restarted every day.
        DateTimeOffset now = timeProvider.GetUtcNow();
        LastReportAt = lastReportAt < now ? lastReportAt : now;
        _timeBeforeRestart = now - LastReportAt;
        _startedAt = timeProvider.GetTimestamp();
    }
}
