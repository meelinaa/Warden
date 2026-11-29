using Warden.Domain.Monitoring;

namespace Warden.Tests.TestDoubles;

/// <summary>
/// In-memory target that behaves like a real service: starting and stopping it changes its status.
/// </summary>
public sealed class FakeMonitorTarget(HealthStatus status) : IMonitorTarget
{
    public HealthStatus Status { get; set; } = status;

    /// <summary>
    /// The status after a successful start. Use Crashed for a service that is not ready yet.
    /// </summary>
    public HealthStatus StatusAfterStart { get; set; } = HealthStatus.Running;

    /// <summary>
    /// The status after a successful stop. Use Crashed for a container that does not exist.
    /// </summary>
    public HealthStatus StatusAfterStop { get; set; } = HealthStatus.Stopped;

    /// <summary>
    /// If set, every start fails with this error.
    /// </summary>
    public Exception? StartError { get; set; }

    /// <summary>
    /// If set, every stop fails with this error.
    /// </summary>
    public Exception? StopError { get; set; }

    /// <summary>
    /// If set, starting the dependent services fails with this error.
    /// </summary>
    public Exception? DependentsError { get; set; }

    /// <summary>
    /// Is called before every health check.
    /// </summary>
    public Action? OnCheck { get; set; }

    /// <summary>
    /// Is called before every start.
    /// </summary>
    public Action? OnStart { get; set; }

    public bool IsObserveOnly { get; set; }

    public bool IsNone { get; set; }

    public int Starts { get; private set; }
    public int Stops { get; private set; }
    public int DependentStarts { get; private set; }
    public int DependentsForgotten { get; private set; }

    public Task StartAsync(CancellationToken ct = default)
    {
        OnStart?.Invoke();
        Starts++;
        if (StartError is not null)
            return Task.FromException(StartError);

        Status = StatusAfterStart;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct = default)
    {
        Stops++;
        if (StopError is not null)
            return Task.FromException(StopError);

        Status = StatusAfterStop;
        return Task.CompletedTask;
    }

    public Task StartDependentsAsync(CancellationToken ct = default)
    {
        DependentStarts++;
        return DependentsError is null ? Task.CompletedTask : Task.FromException(DependentsError);
    }

    public void ForgetDependents() => DependentsForgotten++;

    public Task<HealthStatus> CheckHealthAsync(CancellationToken ct = default)
    {
        OnCheck?.Invoke();
        return Task.FromResult(Status);
    }
}
