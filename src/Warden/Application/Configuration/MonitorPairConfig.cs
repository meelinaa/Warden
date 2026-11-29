using Warden.Domain.StateMachine;

namespace Warden.Application.Configuration;

/// <summary>
/// Represents the configuration for a monitor pair.
/// Defines the main and fallback targets and parameters like health check intervals and thresholds.
/// </summary>
public class MonitorPairConfig
{
    public string Name { get; set; } = string.Empty;
    public MonitorTargetConfig Main { get; set; } = new();
    public MonitorTargetConfig Fallback { get; set; } = new();
    public int HealthCheckIntervalSeconds { get; set; } = 5;

    /// <summary>
    /// Failed checks in a row before the fallback takes over. With 1, the first failed check is enough.
    /// </summary>
    public int FailureThreshold { get; set; } = PairPolicy.Default.FailureThreshold;

    /// <summary>
    /// Successful checks in a row in Recovering before the fallback is stopped and the pair is healthy again.
    /// </summary>
    public int RecoveryThreshold { get; set; } = PairPolicy.Default.RecoveryThreshold;

    /// <summary>
    /// How long a target may be changing its status, for example while starting. After that, every check counts as failed.
    /// </summary>
    public int PendingTimeoutSeconds { get; set; } = (int)PairPolicy.Default.PendingTimeout.TotalSeconds;

    /// <summary>
    /// True if Warden itself starts the main service again after a failover. Both services then run at the same time
    /// until the main service is stable. Must be false if that is not possible, for example if both use the same port.
    /// </summary>
    public bool AutomaticRecovery { get; set; } = PairPolicy.Default.AutomaticRecovery;

    /// <summary>
    /// Pause between a failover and the first attempt to start the main service again. It doubles after each failure.
    /// </summary>
    public int RecoveryDelaySeconds { get; set; } = (int)PairPolicy.Default.RecoveryDelay.TotalSeconds;

    /// <summary>
    /// Returns the settings that define when the pair switches between its targets.
    /// </summary>
    public PairPolicy ToPolicy() => new()
    {
        FailureThreshold = FailureThreshold,
        RecoveryThreshold = RecoveryThreshold,
        PendingTimeout = TimeSpan.FromSeconds(PendingTimeoutSeconds),
        AutomaticRecovery = AutomaticRecovery,
        RecoveryDelay = TimeSpan.FromSeconds(RecoveryDelaySeconds)
    };
}
