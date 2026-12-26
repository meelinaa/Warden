namespace Warden.Domain.StateMachine;

/// <summary>
/// Limits how often something is tried. Once the pauses begin, each one is twice as long as the one before.
/// </summary>
/// <param name="attemptsWithoutPause">How many attempts are allowed before the first pause.</param>
internal sealed class RetryBackoff(TimeProvider timeProvider, TimeSpan firstPause, TimeSpan maxPause, int attemptsWithoutPause)
{
    private int _attempts;
    private long _lastAttempt;

    /// <summary>
    /// True if the next attempt is allowed now.
    /// </summary>
    public bool IsDue => timeProvider.GetElapsedTime(_lastAttempt) >= CurrentPause;

    private TimeSpan CurrentPause => _attempts < attemptsWithoutPause
        ? TimeSpan.Zero
        : TimeSpan.FromSeconds(Math.Min(maxPause.TotalSeconds, firstPause.TotalSeconds * Math.Pow(2, _attempts - attemptsWithoutPause)));

    /// <summary>
    /// Creates a backoff for urgent attempts. Its pauses grow from 5 seconds to 1 minute.
    /// </summary>
    public static RetryBackoff CreateUrgent(TimeProvider timeProvider, int attemptsWithoutPause)
        => new(timeProvider, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(1), attemptsWithoutPause);

    public void RegisterAttempt()
    {
        _attempts++;
        _lastAttempt = timeProvider.GetTimestamp();
    }

    public void Reset() => _attempts = 0;
}
