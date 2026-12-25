using Warden.Application.Configuration;

namespace Warden.Api.Dashboard;

/// <summary>
/// What is entered in the dashboard for a new pair. It is checked like every pair when it is added, so this class does not check anything.
/// </summary>
public sealed class PairInput
{
    private static readonly MonitorPairConfig Defaults = new();

    public string Name { get; set; } = "";

    public TargetInput Main { get; set; } = new() { Type = TargetInput.DefaultType };

    public TargetInput Fallback { get; set; } = new() { Type = TargetInput.DefaultType };

    public int HealthCheckIntervalSeconds { get; set; } = Defaults.HealthCheckIntervalSeconds;

    public int FailureThreshold { get; set; } = Defaults.FailureThreshold;

    public int RecoveryThreshold { get; set; } = Defaults.RecoveryThreshold;

    public int PendingTimeoutSeconds { get; set; } = Defaults.PendingTimeoutSeconds;

    public bool AutomaticRecovery { get; set; } = Defaults.AutomaticRecovery;

    public int RecoveryDelaySeconds { get; set; } = Defaults.RecoveryDelaySeconds;

    /// <summary>
    /// Returns the pair. Spaces at the beginning and the end are removed, because nobody can see them.
    /// </summary>
    public MonitorPairConfig ToConfig() => new()
    {
        Name = Name.Trim(),
        Main = Main.ToConfig(),
        Fallback = Fallback.ToConfig(),
        HealthCheckIntervalSeconds = HealthCheckIntervalSeconds,
        FailureThreshold = FailureThreshold,
        RecoveryThreshold = RecoveryThreshold,
        PendingTimeoutSeconds = PendingTimeoutSeconds,
        AutomaticRecovery = AutomaticRecovery,
        RecoveryDelaySeconds = RecoveryDelaySeconds
    };
}
