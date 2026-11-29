namespace Warden.Domain.StateMachine;

/// <summary>
/// Limits how often something is retried. The first retry is allowed at once,
/// after that the pauses grow from 5 seconds up to 1 minute.
/// </summary>
internal sealed class RetryBackoff(TimeProvider timeProvider)
{
    private const double FirstPauseSeconds = 5;
    private const double MaxPauseSeconds = 60;

    private int _attempts;
    private long _lastAttempt;

    /// <summary>
    /// True if the next attempt is allowed now.
    /// </summary>
    public bool IsDue => timeProvider.GetElapsedTime(_lastAttempt) >= CurrentPause;

    private TimeSpan CurrentPause => _attempts <= 1
        ? TimeSpan.Zero
        : TimeSpan.FromSeconds(Math.Min(MaxPauseSeconds, FirstPauseSeconds * Math.Pow(2, _attempts - 2)));

    public void RegisterAttempt()
    {
        _attempts++;
        _lastAttempt = timeProvider.GetTimestamp();
    }

    public void Reset() => _attempts = 0;
}
