using Warden.Domain.Monitoring;

namespace Warden.Domain.StateMachine;

/// <summary>
/// Takes care of the fallback: starts it for a failover, supervises it while it replaces the main service
/// and stops it when it is no longer needed. <see cref="PairStateMachine"/> decides when this happens.
/// </summary>
internal sealed class FallbackController(string pairName, IMonitorTarget target, PairPolicy policy, TimeProvider timeProvider, PairReporter reporter)
{
    private readonly CheckStreak _checks = new(policy.PendingTimeout, timeProvider);
    private readonly RetryBackoff _starts = RetryBackoff.CreateUrgent(timeProvider, attemptsWithoutPause: 2);
    private readonly RetryBackoff _stops = RetryBackoff.CreateUrgent(timeProvider, attemptsWithoutPause: 2);
    private bool _hasBeenStable; // Since the failover or the last fresh start. If only Warden was restarted, it probably was stable before.

    /// <summary>
    /// The result of the last check. Null before the first check, or if there is no fallback.
    /// </summary>
    public HealthStatus? Health { get; set; }

    /// <summary>
    /// True if a failure has been reported, until the fallback is stable again or the next failover begins.
    /// </summary>
    public bool IsFailureReported { get; set; }

    /// <summary>
    /// True if it has been reported that the fallback cannot be stopped, until it is stopped or the next failover begins.
    /// </summary>
    public bool IsStopFailureReported { get; set; }

    /// <summary>
    /// False if the fallback has failed, or if Warden cannot start it at all.
    /// </summary>
    public bool IsAvailable => !IsFailureReported && !target.IsObserveOnly;

    /// <summary>
    /// True after enough failed checks. Before that, the fallback may still be starting, or only single checks have failed.
    /// A known failure needs no more patience.
    /// </summary>
    private bool HasFailed => IsFailureReported || _checks.Failures >= policy.FailureThreshold;

    /// <summary>
    /// Starts the fallback for a failover.
    /// </summary>
    /// <param name="status">The last known status of the fallback.</param>
    /// <param name="isNewOutage">If true, problems from earlier outages no longer count. If false, the failover is only repeated
    /// after a restart of Warden. The admin still knows what has already been reported, and the fallback may be in use.</param>
    /// <returns>An error for <see cref="ReportStartFailureAsync"/>, or null if the fallback was started.</returns>
    public async Task<Exception?> StartForFailoverAsync(HealthStatus? status, bool isNewOutage)
    {
        // An unhealthy fallback that is already running needs a fresh start, for example if it did not get its port before.
        // If it may be in use, a single failed check is not enough for this.
        bool needsFreshStart = status == HealthStatus.Crashed && (isNewOutage || HasFailed);
        if (needsFreshStart)
            await StopTargetAsync();

        // If the fallback just keeps running, its checks still count. If it hangs later, it may be restarted.
        bool keepsRunning = !isNewOutage && !needsFreshStart && status is HealthStatus.Running or HealthStatus.Crashed;
        if (!keepsRunning)
            _checks.Reset();

        _hasBeenStable = keepsRunning;
        _starts.Reset();
        _stops.Reset();

        if (isNewOutage)
        {
            IsFailureReported = false;
            IsStopFailureReported = false;
        }

        return await TryStartAsync();
    }

    /// <summary>
    /// Makes sure that the fallback is running after a failed recovery. Normally, it still is, but someone may have
    /// stopped it to switch back by hand. If it is known to have failed, the supervision starts it when it is due.
    /// </summary>
    /// <returns>An error for <see cref="ReportStartFailureAsync"/>, or null if there was none.</returns>
    public async Task<Exception?> EnsureStartedAsync()
    {
        if (IsFailureReported)
            return null;

        _checks.Reset();
        return await TryStartAsync();
    }

    /// <summary>
    /// Describes for the admin whether the fallback has been started.
    /// </summary>
    /// <param name="error">The result of <see cref="StartForFailoverAsync"/>.</param>
    public string DescribeStart(Exception? error) => target.IsNone ? "There is no fallback."
        : target.IsObserveOnly ? "There is no fallback that Warden can start."
        : error is null ? "The fallback has been started."
        : "The fallback could not be started.";

    public Task ReportStartFailureAsync(Exception error)
        => ReportFailureAsync($"The fallback for {pairName} could not be started ({error.Message}).");

    /// <summary>
    /// Only counts a check. Before the failover is repeated after a restart of Warden, the fallback must not be started yet,
    /// because the main service may be running and using its port. The result decides whether it needs a fresh start.
    /// </summary>
    public void Observe(HealthStatus status) => _checks.Add(status);

    /// <summary>
    /// Watches the fallback while it replaces the main service. If it fails, this is reported once
    /// and Warden keeps trying to start it, with growing pauses between the attempts.
    /// </summary>
    public async Task SuperviseAsync(HealthStatus status)
    {
        switch (_checks.Add(status))
        {
            case CheckResult.Success:
                if (_checks.Successes >= policy.RecoveryThreshold)
                    await HandleStableAsync();
                break;

            case CheckResult.Failure:
                if (HasFailed)
                    await HandleFailureAsync(status);
                break;
        }
    }

    /// <summary>
    /// Stops the fallback. If this fails, <see cref="StopIfRunningAsync"/> repeats it.
    /// </summary>
    /// <returns>An error for <see cref="ReportStopFailureAsync"/>, or null if the fallback was stopped.</returns>
    public Task<Exception?> TryStopAsync()
    {
        _stops.RegisterAttempt();
        return StopTargetAsync();
    }

    /// <summary>
    /// Reports that the fallback could not be stopped, but only once until it is stopped or the next failover begins.
    /// </summary>
    public async Task ReportStopFailureAsync(Exception error)
    {
        if (IsStopFailureReported)
            return;

        IsStopFailureReported = true;
        await reporter.NotifyAsync(new FallbackNotStopped($"The fallback for {pairName} could not be stopped ({error.Message}). "
            + "If it is still running next to the main service, both could do the same work. Warden keeps trying to stop it."));
    }

    /// <summary>
    /// Stops a fallback that is running although the main service is stable, for example after a restart of the server.
    /// Otherwise, both services could do the same work. A failed stop is repeated with growing pauses.
    /// </summary>
    public async Task StopIfRunningAsync(HealthStatus status)
    {
        if (IsStopFailureReported && status == HealthStatus.Stopped)
        {
            IsStopFailureReported = false;
            await reporter.NotifyAsync(new FallbackStopped($"The fallback for {pairName} is no longer running."));
        }

        // A crashed fallback may also be running, but this is not certain. For example, its container may not exist.
        // Warden tries to stop it as well, but without an alert.
        bool isRunning = status is HealthStatus.Running or HealthStatus.Paused;
        if (!isRunning && status != HealthStatus.Crashed || target.IsObserveOnly || !_stops.IsDue)
            return;

        Exception? error = await TryStopAsync();
        if (!isRunning)
            return;

        if (error is not null)
        {
            await ReportStopFailureAsync(error);
            return;
        }

        IsStopFailureReported = false;
        await reporter.NotifyAsync(new FallbackStopped($"The fallback for {pairName} was running although the main service is healthy. Warden has stopped it."));
    }

    /// <summary>
    /// Forgets all earlier outages after a maintenance.
    /// </summary>
    public void ForgetOutages()
    {
        _checks.Reset();
        _starts.Reset();
        _stops.Reset();
        _hasBeenStable = false;
        IsFailureReported = false;
        IsStopFailureReported = false;
        target.ForgetDependents();
    }

    private async Task HandleStableAsync()
    {
        _starts.Reset();

        if (!_hasBeenStable)
        {
            _hasBeenStable = true;
            await reporter.TryAsync("start dependents of fallback target", () => target.StartDependentsAsync());
        }

        if (!IsFailureReported)
            return;

        IsFailureReported = false;
        await reporter.NotifyAsync(new FallbackRecovered($"The fallback for {pairName} is running again."));
    }

    private async Task HandleFailureAsync(HealthStatus status)
    {
        await ReportFailureAsync($"The fallback for {pairName} is down (status: {status}).");

        if (!_starts.IsDue)
            return;

        // If the fallback is running but hangs, starting it would have no effect, so it is stopped first. This happens
        // only once, and only if it was stable before. Otherwise, it may still be starting, or the cause is elsewhere.
        bool hangs = status is not (HealthStatus.Stopped or HealthStatus.Paused);
        if (hangs && _hasBeenStable)
        {
            _hasBeenStable = false;
            await StopTargetAsync();
        }

        await TryStartAsync();
    }

    /// <summary>
    /// Reports a failure, but only once until the fallback is stable again or the next failover begins.
    /// </summary>
    private async Task ReportFailureAsync(string reason)
    {
        if (IsFailureReported)
            return;

        IsFailureReported = true;
        string nextStep = target.IsObserveOnly
            ? "Warden can only check the fallback, not start it."
            : "Warden keeps trying to start the fallback.";
        await reporter.NotifyAsync(new FallbackFailed($"{reason} The service may be unavailable. {nextStep}"));
    }

    private Task<Exception?> TryStartAsync()
    {
        _starts.RegisterAttempt();
        return reporter.TryAsync("start fallback target", () => target.StartAsync());
    }

    private Task<Exception?> StopTargetAsync() => reporter.TryAsync("stop fallback target", () => target.StopAsync());
}
