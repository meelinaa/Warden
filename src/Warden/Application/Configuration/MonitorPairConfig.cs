namespace Warden.Application.Configuration;

/// <summary>
/// Represents the configuration for a monitor pair.
/// Defines the main and fallback targets and parameters like health check intervals.
/// </summary>
public class MonitorPairConfig
{
    public string Name { get; set; } = string.Empty;
    public MonitorTargetConfig Main { get; set; } = new();
    public MonitorTargetConfig Fallback { get; set; } = new();
    public int HealthCheckIntervalSeconds { get; set; } = 5;
}
