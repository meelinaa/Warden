namespace Warden.Application.Monitoring;

/// <summary>
/// Tells the dashboard that something has changed, for example the state of a pair, the result of a check or the list of pairs.
/// Notifying never waits, so the dashboard cannot slow down the monitoring.
/// </summary>
public sealed class StatusFeed
{
    private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes with the next change. A change that happens after this was read completes it as well.
    /// </summary>
    public Task NextChange => Volatile.Read(ref _next).Task;

    public void Notify() => Interlocked.Exchange(ref _next, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult();
}
