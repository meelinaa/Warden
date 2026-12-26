using Warden.Domain.Monitoring;

namespace Warden.Domain.StateMachine;

/// <summary>
/// Reports everything that happens to a pair. It also runs the checks and operations on the targets,
/// because their errors are reported instead of thrown.
/// </summary>
internal sealed class PairReporter(string pairName)
{
    /// <summary>
    /// The handlers are called one after another, and Warden waits for them.
    /// </summary>
    public event Func<PairEvent, Task>? OnEventAsync;

    /// <summary>
    /// How often Warden has tried to start or stop something.
    /// </summary>
    public int OperationCount { get; private set; }

    /// <summary>
    /// Checks a target. A check that throws counts as failed, so a faulty check can never block a failover.
    /// </summary>
    public async Task<HealthStatus> CheckAsync(IMonitorTarget target, string role, CancellationToken ct)
    {
        try
        {
            return await target.CheckHealthAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            await NotifyAsync(new OperationFailed($"Health check of the {role} target for '{pairName}' failed: {ex.Message}"));
            return HealthStatus.Crashed;
        }
    }

    /// <summary>
    /// Runs an operation on a target. An error is reported and returned instead of thrown, so the next steps still run.
    /// </summary>
    public async Task<Exception?> TryAsync(string operation, Func<Task> action)
    {
        OperationCount++;
        try
        {
            await action();
            return null;
        }
        catch (Exception ex)
        {
            await NotifyAsync(new OperationFailed($"Failed to {operation} for '{pairName}': {ex.Message}"));
            return ex;
        }
    }

    /// <summary>
    /// Calls the handlers one after another. A handler that fails affects neither the others nor the caller.
    /// Its error is reported, but only once. Otherwise, a handler that always fails would be called forever.
    /// </summary>
    public async Task NotifyAsync(PairEvent pairEvent)
    {
        foreach (Func<PairEvent, Task> handler in Delegate.EnumerateInvocationList(OnEventAsync))
        {
            try
            {
                await handler(pairEvent);
            }
            catch (Exception ex)
            {
                if (pairEvent is not OperationFailed)
                    await NotifyAsync(new OperationFailed($"A notification for '{pairName}' failed: {ex.Message}"));
            }
        }
    }
}
