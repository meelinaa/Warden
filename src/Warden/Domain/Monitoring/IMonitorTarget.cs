namespace Warden.Domain.Monitoring;

/// <summary>
/// Defines the interface for a monitor target.
/// A target can be a service, a container, or a simple HTTP endpoint.
/// </summary>
public interface IMonitorTarget
{
    /// <summary>
    /// True if Warden can only check the target, but neither start nor stop it.
    /// </summary>
    bool IsObserveOnly => false;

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
    /// <exception cref="OperationCanceledException">
    /// <paramref name="ct"/> was cancelled because Warden is stopping. This is not a failed check.
    /// </exception>
    Task<HealthStatus> CheckHealthAsync(CancellationToken ct = default);
}