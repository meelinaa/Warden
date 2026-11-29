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
}
