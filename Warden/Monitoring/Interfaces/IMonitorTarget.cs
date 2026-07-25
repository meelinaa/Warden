using Warden.Enums;

namespace Warden.Monitoring.Interfaces;

/// <summary>
/// Defines the interface for a monitor target.
/// A target can be a service, a container, or a simple HTTP endpoint.
/// </summary>
public interface IMonitorTarget
{
    /// <summary>
    /// Starts the target.
    /// </summary>
    Task StartAsync(CancellationToken ct = default);

    /// <summary>
    /// Stops the target.
    /// </summary>
    Task StopAsync(CancellationToken ct = default);

    /// <summary>
    /// Checks the health status of the target.
    /// </summary>
    Task<HealthStatus> CheckHealthAsync(CancellationToken ct = default);
}