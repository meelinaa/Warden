namespace Warden.Domain.StateMachine;

/// <summary>
/// Defines when a pair switches between its targets. All default values are defined here.
/// </summary>
public sealed record PairPolicy
{
    public static PairPolicy Default { get; } = new();

    /// <summary>
    /// Failed checks in a row before the fallback takes over. With 1, the first failed check is enough.
    /// </summary>
    public int FailureThreshold { get; init; } = 3;

    /// <summary>
    /// Successful checks in a row in Recovering before the fallback is stopped and the pair is healthy again.
    /// </summary>
    public int RecoveryThreshold { get; init; } = 2;

    /// <summary>
    /// How long a target may be changing its status, for example while starting. After that, every check counts as failed.
    /// </summary>
    public TimeSpan PendingTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// True if Warden itself starts the main service again after a failover. Both services then run at the same time
    /// until the main service is stable. Must be false if that is not possible, for example if both use the same port.
    /// </summary>
    public bool AutomaticRecovery { get; init; } = true;

    /// <summary>
    /// Pause between a failover and the first attempt to start the main service again. It doubles after each failure.
    /// </summary>
    public TimeSpan RecoveryDelay { get; init; } = TimeSpan.FromSeconds(60);
}
