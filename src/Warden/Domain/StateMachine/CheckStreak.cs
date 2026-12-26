using Warden.Domain.Monitoring;

namespace Warden.Domain.StateMachine;

/// <summary>
/// Evaluates the health checks of a target and counts how many in a row succeeded or failed.
/// </summary>
/// <param name="pendingTimeout">How long the target may be changing its status before a check counts as failed.</param>
internal sealed class CheckStreak(TimeSpan pendingTimeout, TimeProvider timeProvider)
{
    private long? _pendingSince;

    public int Failures { get; private set; }
    public int Successes { get; private set; }

    /// <summary>
    /// True if at least one check has been successful since the last reset.
    /// </summary>
    public bool HasSucceeded { get; private set; }

    /// <summary>
    /// Evaluates and counts a check. A pending check interrupts successful checks, because the target is not stable.
    /// It does not interrupt failed checks, otherwise a service that keeps crashing and starting would never fail.
    /// </summary>
    public CheckResult Add(HealthStatus status)
    {
        CheckResult result = Evaluate(status);
        Successes = result == CheckResult.Success ? Successes + 1 : 0;
        HasSucceeded |= result == CheckResult.Success;

        if (result == CheckResult.Success)
            Failures = 0;
        else if (result == CheckResult.Failure)
            Failures++;

        return result;
    }

    public void Reset()
    {
        Failures = 0;
        Successes = 0;
        HasSucceeded = false;
        _pendingSince = null;
    }

    private CheckResult Evaluate(HealthStatus status)
    {
        switch (status)
        {
            case HealthStatus.StartPending:
            case HealthStatus.StopPending:
            case HealthStatus.PausePending:
            case HealthStatus.ContinuePending:
                _pendingSince ??= timeProvider.GetTimestamp();
                return timeProvider.GetElapsedTime(_pendingSince.Value) < pendingTimeout ? CheckResult.Pending : CheckResult.Failure;

            default:
                _pendingSince = null;
                return status == HealthStatus.Running ? CheckResult.Success : CheckResult.Failure;
        }
    }
}
