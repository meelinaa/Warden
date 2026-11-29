namespace Warden.Domain.StateMachine;

/// <summary>
/// Decides when Warden may try to start the main service again. Every failure of the main service leads to a longer
/// pause, so a service that keeps crashing is not restarted all the time.
/// </summary>
internal sealed class RecoverySchedule
{
    private static readonly TimeSpan MaxPause = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How long the main service must be healthy after a recovery before earlier failures no longer count.
    /// </summary>
    private static readonly TimeSpan StablePeriod = TimeSpan.FromMinutes(30);

    private readonly TimeProvider _timeProvider;
    private readonly RetryBackoff _normalAttempts;
    private readonly RetryBackoff _urgentAttempts;
    private long? _healthySince;

    /// <param name="firstPause">Pause after the first failure. Each further failure doubles it, up to 30 minutes.</param>
    public RecoverySchedule(TimeProvider timeProvider, TimeSpan firstPause)
    {
        _timeProvider = timeProvider;

        // The failure that caused the failover counts as the first attempt, so even the first recovery has to wait.
        TimeSpan maxPause = firstPause > MaxPause ? firstPause : MaxPause;
        _normalAttempts = new RetryBackoff(timeProvider, firstPause, maxPause, attemptsWithoutPause: 1);
        _urgentAttempts = RetryBackoff.CreateUrgent(timeProvider, attemptsWithoutPause: 1);
    }

    /// <summary>
    /// Returns true if an attempt is allowed now.
    /// </summary>
    /// <param name="isUrgent">True if there is no working fallback. The pauses are then at most 1 minute long.</param>
    public bool IsDue(bool isUrgent) => isUrgent ? _urgentAttempts.IsDue : _normalAttempts.IsDue;

    /// <summary>
    /// Starts the next pause, because the main service has failed. This can be a failover or a failed recovery.
    /// </summary>
    public void RegisterFailure()
    {
        if (_healthySince is { } healthySince && _timeProvider.GetElapsedTime(healthySince) >= StablePeriod)
        {
            _normalAttempts.Reset();
            _urgentAttempts.Reset();
        }

        _healthySince = null;
        _normalAttempts.RegisterAttempt();
        _urgentAttempts.RegisterAttempt();
    }

    /// <summary>
    /// Remembers that the main service is healthy from now on.
    /// </summary>
    public void RegisterRecovery() => _healthySince = _timeProvider.GetTimestamp();
}
