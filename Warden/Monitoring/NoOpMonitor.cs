using Warden.Enums;
using Warden.Monitoring.Interfaces;

namespace Warden.Monitoring;

/// <summary>
/// A dummy monitor that intentionally does nothing and always reports a running status.
/// Useful as a fallback target when a service does not have a real fallback logic (like a pure web ping).
/// </summary>
public class NoOpMonitor : IMonitorTarget
{
    /// <inheritdoc/>
    public Task<HealthStatus> CheckHealthAsync(CancellationToken ct)
    {
        return Task.FromResult(HealthStatus.Running);
    }

    /// inheritdoc />
    public Task StartAsync(CancellationToken ct = default)
    {
        return Task.CompletedTask;
    }

    /// inheritdoc />
    public Task StopAsync(CancellationToken ct = default)
    {
        return Task.CompletedTask;
    }
}
