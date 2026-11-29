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
    /// True if there is no real target. This is only possible for the fallback.
    /// </summary>
    bool IsNone => false;

    /// <summary>
    /// Starts the target.
    /// </summary>
    Task StartAsync(CancellationToken ct = default);

    /// <summary>
    /// Stops the target.
    /// </summary>
    Task StopAsync(CancellationToken ct = default);

    /// <summary>
    /// Starts everything that was stopped together with the target, for example dependent Windows services.
    /// This is called once the target is stable.
    /// </summary>
    Task StartDependentsAsync(CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Forgets everything that was stopped together with the target, so it is not started later.
    /// </summary>
    void ForgetDependents()
    {
    }

    /// <summary>
    /// Checks the health status of the target.
    /// </summary>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="ct"/> was cancelled because Warden is stopping. This is not a failed check.
    /// </exception>
    Task<HealthStatus> CheckHealthAsync(CancellationToken ct = default);
}
