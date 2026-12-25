namespace Warden.Domain.Monitoring;

/// <summary>
/// Defines the interface for a monitor target.
/// A target can be a service, a container, or a simple HTTP endpoint.
/// Only a check can be cancelled. Starting and stopping have no token on purpose: If Warden is stopped during a switch between
/// the services, it has to complete the switch first. Otherwise, possibly none of them would be running.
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
    Task StartAsync();

    /// <summary>
    /// Stops the target.
    /// </summary>
    Task StopAsync();

    /// <summary>
    /// Starts everything that was stopped together with the target, for example dependent Windows services.
    /// This is called once the target is stable.
    /// </summary>
    Task StartDependentsAsync() => Task.CompletedTask;

    /// <summary>
    /// Forgets everything that was stopped together with the target, so it is not started later.
    /// </summary>
    void ForgetDependents()
    {
    }

    /// <summary>
    /// Checks the health status of the target.
    /// </summary>
    /// <param name="ct">Cancelled when Warden is stopped or the pair is removed.</param>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled. This is not a failed check.</exception>
    Task<HealthStatus> CheckHealthAsync(CancellationToken ct);
}
