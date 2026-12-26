using Warden.Domain.Monitoring;

namespace Warden.Domain.StateMachine;

/// <summary>
/// Takes care of the main service: evaluates its checks, stops it, starts it again after a failover
/// and knows when the next attempt is due. <see cref="PairStateMachine"/> decides when this happens.
/// </summary>
internal sealed class MainServiceController(string pairName, IMonitorTarget target, PairPolicy policy, TimeProvider timeProvider, PairReporter reporter)
{
    private readonly CheckStreak _checks = new(policy.PendingTimeout, timeProvider);
    private RecoverySchedule _recoverySchedule = new(timeProvider, policy.RecoveryDelay);
    private Exception? _startError;

    /// <summary>
    /// The result of the last check. Null before the first check.
    /// </summary>
    public HealthStatus? Health { get; set; }

    /// <summary>
    /// True if Warden has started the main service to return to it, and has not stopped it since then.
    /// </summary>
    public bool IsStartedByWarden { get; set; }

    /// <summary>
    /// True if a failed return to the main service has already been reported during this outage.
    /// </summary>
    public bool IsRecoveryFailureReported { get; set; }

    /// <summary>
    /// True after enough successful checks in a row.
    /// </summary>
    public bool IsStable => _checks.Successes >= policy.RecoveryThreshold;

    /// <summary>
    /// True after enough failed checks in a row.
    /// </summary>
    public bool HasFailed => _checks.Failures >= policy.FailureThreshold;

    /// <summary>
    /// True if Warden has just started the main service, so it may need some time to become healthy.
    /// </summary>
    public bool IsStillStarting => IsStartedByWarden && !_checks.HasSucceeded && !HasFailed;

    /// <summary>
    /// Evaluates and counts a check.
    /// </summary>
    public CheckResult AddCheck(HealthStatus status)
    {
        CheckResult result = _checks.Add(status);
        if (result == CheckResult.Success)
            _startError = null; // If the main service fails later, this was not the reason.

        return result;
    }

    public void ResetChecks() => _checks.Reset();

    /// <summary>
    /// Returns true if Warden may try to start the main service now.
    /// </summary>
    /// <param name="isUrgent">True if there is no working fallback.</param>
    public bool IsRecoveryDue(bool isUrgent) => policy.AutomaticRecovery && !target.IsObserveOnly && _recoverySchedule.IsDue(isUrgent);

    /// <summary>
    /// Starts the next pause before Warden may try to start the main service again.
    /// </summary>
    public void RegisterFailure() => _recoverySchedule.RegisterFailure();

    /// <summary>
    /// Remembers that the main service is healthy from now on.
    /// </summary>
    public void RegisterRecovery() => _recoverySchedule.RegisterRecovery();

    public async Task StopAsync()
    {
        if (await reporter.TryAsync("stop main target", () => target.StopAsync()) is null)
            IsStartedByWarden = false;
    }

    /// <summary>
    /// Starts the main service again. The next checks show whether this works.
    /// </summary>
    /// <returns>An error, or null if the main service was started.</returns>
    public async Task<Exception?> RestartAsync()
    {
        // If the main service is still running but hangs, starting it would have no effect.
        await StopAsync();
        _startError = await reporter.TryAsync("start main target", () => target.StartAsync());
        return _startError;
    }

    /// <summary>
    /// Starts the services that depend on the main service again.
    /// </summary>
    /// <returns>An error, or null if there was none.</returns>
    public Task<Exception?> StartDependentsAsync()
        => reporter.TryAsync("start dependents of main target", () => target.StartDependentsAsync());

    /// <summary>
    /// Forgets the checks and pauses of all earlier outages after a maintenance.
    /// </summary>
    public void ForgetOutages()
    {
        _checks.Reset();
        _recoverySchedule = new RecoverySchedule(timeProvider, policy.RecoveryDelay);
        target.ForgetDependents();
    }

    /// <summary>
    /// Reports a failed recovery. Warden may need many attempts, so it only reports its first failed attempt in an outage.
    /// Whoever starts the main service by hand is always informed.
    /// </summary>
    public async Task ReportRecoveryFailureAsync(bool wasStartedByWarden)
    {
        string message = $"The return to the main service for {pairName} failed. {DescribeFailedRecovery()}";
        await reporter.NotifyAsync(new OperationFailed(message));

        if (wasStartedByWarden && IsRecoveryFailureReported)
            return;

        IsRecoveryFailureReported = true;
        string note = wasStartedByWarden ? " Further failed attempts are only logged." : "";
        await reporter.NotifyAsync(new RecoveryFailed($"{message} {DescribeWayBack()}{note}"));
    }

    public string DescribePassedChecks() => DescribeChecks(_checks.Successes);

    public string DescribeFailedChecks() => $"{DescribeChecks(_checks.Failures)} (status: {Health})";

    public string DescribeFailedRecovery() => _startError is null
        ? $"It is not healthy (status: {Health})."
        : $"It could not be started ({_startError.Message}).";

    /// <summary>
    /// Describes what happens next, so the admin knows whether there is something to do.
    /// </summary>
    public string DescribeWayBack()
    {
        if (target.IsObserveOnly)
            return "Warden cannot start the main service, but returns to it once it is available again.";

        return policy.AutomaticRecovery
            ? "Warden keeps trying to start the main service again, with growing pauses."
            : "Automatic recovery is turned off, so start the main service by hand. If both services cannot run at the same time, "
                + "turn on the maintenance mode first, then stop the fallback, start the main service and turn it off again.";
    }

    private static string DescribeChecks(int count) => count == 1 ? "1 check" : $"{count} checks in a row";
}
