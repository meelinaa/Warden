namespace Warden.Domain.StateMachine;

/// <summary>
/// What Warden has to know about a pair after a restart. With it, an outage or a maintenance goes on,
/// and the admin is not informed again about everything that has already been reported.
/// </summary>
/// <param name="StateChangedAt">Since when the pair has been in this state.</param>
public sealed record PairCheckpoint(PairState State, DateTimeOffset StateChangedAt)
{
    /// <summary>
    /// True if a failed return to the main service has already been reported during this outage.
    /// </summary>
    public bool IsRecoveryFailureReported { get; init; }

    /// <summary>
    /// True if the admin knows that the fallback has failed, and it has not been stable since then.
    /// </summary>
    public bool IsFallbackFailureReported { get; init; }

    /// <summary>
    /// True if the admin knows that the fallback cannot be stopped, and it has not been stopped since then.
    /// </summary>
    public bool IsFallbackStopFailureReported { get; init; }
}
