using Stateless;
using Warden.Domain.Monitoring;

namespace Warden.Domain.StateMachine;

/// <summary>
/// Represents the state machine that manages the lifecycle of a main and fallback monitor target pair.
/// It handles health checks, failovers, and recovery processes.
/// </summary>
public class PairStateMachine
{
    private readonly StateMachine<PairState, PairTrigger> _machine;
    private readonly IMonitorTarget _mainTarget;
    private readonly IMonitorTarget _fallbackTarget;
    private readonly PairPolicy _policy;
    private readonly CheckStreak _mainChecks;
    private readonly CheckStreak _fallbackChecks;
    private readonly RecoverySchedule _recoverySchedule;
    private readonly RetryBackoff _fallbackStarts;
    private readonly RetryBackoff _fallbackStops;
    private bool _recoveryStartedByWarden;
    private bool _recoveryFailureReported;
    private Exception? _mainStartError;
    private bool _fallbackFailureReported;
    private bool _fallbackMayBeRestarted;
    private bool _fallbackStopFailed;

    public string Name { get; }
    public PairState CurrentState => _machine.State;
    public HealthStatus? LastMainHealth { get; private set; }
    public HealthStatus? LastFallbackHealth { get; private set; }

    public event Func<PairStateMachine, string, Task>? OnMainServiceCrashedAsync;
    public event Func<PairStateMachine, string, Task>? OnMainServiceRecoveredAsync;
    public event Func<PairStateMachine, string, Task>? OnRecoveryFailedAsync;
    public event Func<PairStateMachine, string, Task>? OnFallbackFailedAsync;
    public event Func<PairStateMachine, string, Task>? OnFallbackRecoveredAsync;
    public event Func<PairStateMachine, string, Task>? OnFallbackStoppedAsync;
    public event Func<PairStateMachine, string, Task>? OnFallbackStopFailedAsync;
    public event Func<PairStateMachine, string, Task>? OnOperationFailedAsync;

    /// <summary>
    /// Initializes a new instance of the PairStateMachine class and configures its state transitions.
    /// </summary>
    /// <param name="name">The unique name of the pair.</param>
    /// <param name="mainTarget">The target that normally does the work.</param>
    /// <param name="fallbackTarget">The target that takes over when the main target fails.</param>
    /// <param name="policy">Defines when the pair switches. Without it, the default values apply.</param>
    /// <param name="timeProvider">Clock for time limits and pauses. Only tests need to replace it.</param>
    public PairStateMachine(string name, IMonitorTarget mainTarget, IMonitorTarget fallbackTarget,
        PairPolicy? policy = null, TimeProvider? timeProvider = null)
    {
        _policy = policy ?? PairPolicy.Default;
        ArgumentOutOfRangeException.ThrowIfLessThan(_policy.FailureThreshold, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_policy.RecoveryThreshold, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_policy.PendingTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_policy.RecoveryDelay, TimeSpan.Zero);

        Name = name;
        _mainTarget = mainTarget;
        _fallbackTarget = fallbackTarget;

        timeProvider ??= TimeProvider.System;
        _mainChecks = new CheckStreak(_policy.PendingTimeout, timeProvider);
        _fallbackChecks = new CheckStreak(_policy.PendingTimeout, timeProvider);
        _recoverySchedule = new RecoverySchedule(timeProvider, _policy.RecoveryDelay);
        _fallbackStarts = RetryBackoff.CreateUrgent(timeProvider, attemptsWithoutPause: 2);
        _fallbackStops = RetryBackoff.CreateUrgent(timeProvider, attemptsWithoutPause: 2);

        _machine = new StateMachine<PairState, PairTrigger>(PairState.Startup);

        // 1. Startup: Clean entry point. 
        // The worker fires "Initialized" to officially start monitoring.
        _machine.Configure(PairState.Startup)
            .Permit(PairTrigger.Initialized, PairState.Healthy);

        // 2. Healthy: The normal state. Main service is running, everything is fine.
        // A failed check only leads to Degraded, so a single hiccup never causes a failover.
        _machine.Configure(PairState.Healthy)
            // Only after a recovery, not when a degraded pair becomes healthy again.
            .OnEntryFromAsync(PairTrigger.RecoveryConfirmed, CompleteRecoveryAsync)
            .Permit(PairTrigger.HealthCheckFailed, PairState.Degraded);

        // 3. Degraded: The last checks failed, but not enough of them in a row for a failover.
        // Nothing is switched yet. A successful check brings the pair back to Healthy.
        _machine.Configure(PairState.Degraded)
            .Permit(PairTrigger.HealthCheckOk, PairState.Healthy)
            .Permit(PairTrigger.DegradedThresholdReached, PairState.FallbackActive);

        // 4. FallbackActive: The fallback replaces the main service.
        _machine.Configure(PairState.FallbackActive)
            .OnEntryFromAsync(PairTrigger.DegradedThresholdReached, FailOverAsync)
            .OnEntryFromAsync(PairTrigger.HealthCheckFailed, AbortRecoveryAsync)
            // Either Warden has started the main service again, or it is running without Warden's help.
            .Permit(PairTrigger.RecoveryStarted, PairState.Recovering)
            .Permit(PairTrigger.HealthCheckOk, PairState.Recovering);

        // 5. Recovering: The main service has been started, but has to prove that it is stable.
        // Until then, the fallback keeps running, so both services run at the same time.
        _machine.Configure(PairState.Recovering)
            .OnEntry(transition =>
            {
                _mainChecks.Reset(); // Only checks made in this state count towards the recovery.
                _recoveryStartedByWarden = transition.Trigger == PairTrigger.RecoveryStarted;
            })
            // If it remains stable for enough checks in a row, go back to Healthy.
            .Permit(PairTrigger.RecoveryConfirmed, PairState.Healthy)
            // If it fails again, go back to the fallback.
            .Permit(PairTrigger.HealthCheckFailed, PairState.FallbackActive);
    }

    /// <summary>
    /// Asynchronously fires a trigger to the state machine.
    /// </summary>
    internal async Task FireAsync(PairTrigger trigger)
    {
        await _machine.FireAsync(trigger);
    }

    /// <summary>
    /// Performs a single monitoring tick. Checks health of both targets and triggers state transitions based on results.
    /// </summary>
    public async Task TickAsync(CancellationToken ct)
    {
        HealthStatus status = await CheckAsync(_mainTarget, "main", ct);
        LastMainHealth = status;

        HealthStatus fallbackStatus = await CheckAsync(_fallbackTarget, "fallback", ct);
        LastFallbackHealth = fallbackStatus;

        // Safety net: results from the moment Warden is stopping must never cause a failover.
        ct.ThrowIfCancellationRequested();

        PairState previousState = _machine.State;
        CheckResult mainResult = _mainChecks.Add(status);

        switch (mainResult)
        {
            case CheckResult.Success:
                await HandleSuccessfulCheckAsync();
                break;

            case CheckResult.Failure:
                await HandleFailedCheckAsync();
                break;
        }

        // After a switch, the status of the fallback is out of date.
        if (_machine.State != previousState)
            return;

        switch (previousState)
        {
            case PairState.Healthy when IsMainStable:
                await StopUnneededFallbackAsync(fallbackStatus);
                break;

            case PairState.FallbackActive or PairState.Recovering when !IsComingBack(mainResult, status):
                await SuperviseFallbackAsync(fallbackStatus);
                break;
        }
    }

    /// <summary>
    /// True after enough successful checks of the main service in a row.
    /// </summary>
    private bool IsMainStable => _mainChecks.Successes >= _policy.RecoveryThreshold;

    /// <summary>
    /// True if Warden may try to start the main service now. Without a working fallback, this is urgent.
    /// </summary>
    private bool IsRecoveryDue => _policy.AutomaticRecovery && !_mainTarget.IsObserveOnly
        && _recoverySchedule.IsDue(isUrgent: _fallbackFailureReported || _fallbackTarget.IsObserveOnly);

    /// <summary>
    /// True if the main service is running or starting. Then the fallback is not supervised, because someone
    /// may have stopped it on purpose to switch back by hand.
    /// </summary>
    private static bool IsComingBack(CheckResult result, HealthStatus status)
        => result == CheckResult.Success
        || (result == CheckResult.Pending && status is HealthStatus.StartPending or HealthStatus.ContinuePending);

    /// <summary>
    /// Checks a target. A check that throws counts as failed, so a faulty check can never block a failover.
    /// </summary>
    private async Task<HealthStatus> CheckAsync(IMonitorTarget target, string role, CancellationToken ct)
    {
        try
        {
            return await target.CheckHealthAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            await ReportOperationFailedAsync($"Health check of the {role} target for '{Name}' failed: {ex.Message}");
            return HealthStatus.Crashed;
        }
    }

    /// <summary>
    /// Brings Degraded back to Healthy. In FallbackActive, the main service is running without Warden's help,
    /// so the recovery begins. Recovering only ends after enough successful checks in a row.
    /// </summary>
    private async Task HandleSuccessfulCheckAsync()
    {
        _mainStartError = null; // If the main service fails later, this was not the reason.

        if (_machine.CanFire(PairTrigger.HealthCheckOk))
            await _machine.FireAsync(PairTrigger.HealthCheckOk);
        else if (IsMainStable && _machine.CanFire(PairTrigger.RecoveryConfirmed))
            await _machine.FireAsync(PairTrigger.RecoveryConfirmed);
    }

    /// <summary>
    /// Turns Healthy into Degraded. Degraded leads to a failover after enough failed checks in a row.
    /// After the failover, Warden starts the main service again when it is due. If that does not work, it goes back.
    /// </summary>
    private async Task HandleFailedCheckAsync()
    {
        switch (_machine.State)
        {
            case PairState.FallbackActive when IsRecoveryDue:
                await StartRecoveryAsync();
                return;

            // If Warden has just started the main service, it may need some time to become healthy.
            // Otherwise, a single failed check is enough, because the fallback is still running.
            case PairState.Recovering when _recoveryStartedByWarden && !_mainChecks.HasSucceeded && _mainChecks.Failures < _policy.FailureThreshold:
                return;
        }

        if (_machine.CanFire(PairTrigger.HealthCheckFailed))
            await _machine.FireAsync(PairTrigger.HealthCheckFailed);

        if (_mainChecks.Failures >= _policy.FailureThreshold && _machine.CanFire(PairTrigger.DegradedThresholdReached))
            await _machine.FireAsync(PairTrigger.DegradedThresholdReached);
    }

    /// <summary>
    /// Stops the main service and starts the fallback. Notifications come last, so they cannot delay the switch.
    /// </summary>
    private async Task FailOverAsync()
    {
        await TryAsync("stop main target", () => _mainTarget.StopAsync());

        // An unhealthy fallback that is already running needs a fresh start, for example if it did not get its port before.
        if (LastFallbackHealth == HealthStatus.Crashed)
            await TryAsync("stop fallback target", () => _fallbackTarget.StopAsync());

        _fallbackChecks.Reset();
        _fallbackStarts.Reset();
        _fallbackStops.Reset();
        _fallbackFailureReported = false;
        _fallbackMayBeRestarted = false;
        _fallbackStopFailed = false;
        Exception? startError = await TryStartFallbackAsync();

        _recoverySchedule.RegisterFailure();
        _recoveryFailureReported = false;

        string fallbackResult = _fallbackTarget.IsObserveOnly ? "There is no fallback that Warden can start."
            : startError is null ? "The fallback has been started."
            : "The fallback could not be started.";
        await NotifyAsync(OnMainServiceCrashedAsync, $"The main service for {Name} failed. {fallbackResult} {DescribeWayBack()}");

        if (startError is not null)
            await ReportFallbackStartFailureAsync(startError);
    }

    /// <summary>
    /// Starts the main service again, while the fallback keeps running. The next checks show whether this works.
    /// </summary>
    private async Task StartRecoveryAsync()
    {
        // If the main service is still running but hangs, starting it would have no effect.
        await TryAsync("stop main target", () => _mainTarget.StopAsync());
        _mainStartError = await TryAsync("start main target", () => _mainTarget.StartAsync());

        // Even after an error, the checks decide. The main service may only be starting slowly.
        await _machine.FireAsync(PairTrigger.RecoveryStarted);
    }

    /// <summary>
    /// Stops the main service, because it failed again during the recovery, and makes sure that the fallback is running.
    /// </summary>
    private async Task AbortRecoveryAsync()
    {
        string reason = _mainStartError is null
            ? $"It is not healthy (status: {LastMainHealth})."
            : $"It could not be started ({_mainStartError.Message}).";

        await TryAsync("stop main target", () => _mainTarget.StopAsync());

        // Normally, the fallback is still running, but someone may have stopped it to switch back by hand.
        // If it is already known to have failed, the supervision starts it when the next attempt is due.
        Exception? fallbackError = null;
        if (!_fallbackFailureReported)
        {
            _fallbackChecks.Reset();
            fallbackError = await TryStartFallbackAsync();
        }

        _recoverySchedule.RegisterFailure();
        await ReportRecoveryFailureAsync(reason);

        if (fallbackError is not null)
            await ReportFallbackStartFailureAsync(fallbackError);
    }

    /// <summary>
    /// Reports a failed recovery. Warden may need many attempts, so it only reports its first failed attempt in an outage.
    /// Whoever starts the main service by hand is always informed.
    /// </summary>
    private async Task ReportRecoveryFailureAsync(string reason)
    {
        string message = $"The return to the main service for {Name} failed. {reason}";
        await ReportOperationFailedAsync(message);

        if (_recoveryStartedByWarden && _recoveryFailureReported)
            return;

        _recoveryFailureReported = true;
        string note = _recoveryStartedByWarden ? " Further failed attempts are only logged." : "";
        await NotifyAsync(OnRecoveryFailedAsync, $"{message} {DescribeWayBack()}{note}");
    }

    /// <summary>
    /// Describes what happens next, so the admin knows whether there is something to do.
    /// </summary>
    private string DescribeWayBack()
    {
        if (_mainTarget.IsObserveOnly)
            return "Warden cannot start the main service, but returns to it once it is available again.";

        return _policy.AutomaticRecovery
            ? "Warden keeps trying to start the main service again, with growing pauses."
            : "Automatic recovery is turned off, so start the main service by hand. If both services cannot run at the same time, "
                + "stop Warden first, then stop the fallback, start the main service and start Warden again.";
    }

    /// <summary>
    /// Stops the fallback, because the main service is stable again.
    /// </summary>
    private async Task CompleteRecoveryAsync()
    {
        _recoverySchedule.RegisterRecovery();

        Exception? stopError = await TryStopFallbackAsync();
        await NotifyAsync(OnMainServiceRecoveredAsync, $"The main service for {Name} has recovered.");

        if (stopError is not null)
            await ReportFailedFallbackStopAsync(stopError);
    }

    /// <summary>
    /// Stops a fallback that is running although the main service is stable, for example after a restart of the server.
    /// Otherwise, both services could do the same work. A failed stop is repeated with growing pauses.
    /// </summary>
    private async Task StopUnneededFallbackAsync(HealthStatus status)
    {
        if (_fallbackStopFailed && status == HealthStatus.Stopped)
        {
            _fallbackStopFailed = false;
            await NotifyAsync(OnFallbackStoppedAsync, $"The fallback for {Name} is no longer running.");
        }

        // After a failed stop, the fallback may still be running even if its check fails.
        bool mayBeRunning = _fallbackStopFailed || status is HealthStatus.Running or HealthStatus.Paused;
        if (!mayBeRunning || _fallbackTarget.IsObserveOnly || !_fallbackStops.IsDue)
            return;

        Exception? stopError = await TryStopFallbackAsync();
        if (stopError is not null)
        {
            await ReportFailedFallbackStopAsync(stopError);
            return;
        }

        _fallbackStopFailed = false;
        await NotifyAsync(OnFallbackStoppedAsync, $"The fallback for {Name} was running although the main service is healthy. Warden has stopped it.");
    }

    /// <summary>
    /// Tries to stop the fallback and counts the attempt for the pauses between attempts.
    /// </summary>
    private Task<Exception?> TryStopFallbackAsync()
    {
        _fallbackStops.RegisterAttempt();
        return TryAsync("stop fallback target", () => _fallbackTarget.StopAsync());
    }

    /// <summary>
    /// Reports that the fallback could not be stopped, but only once until it is stopped or the next failover begins.
    /// </summary>
    private async Task ReportFailedFallbackStopAsync(Exception error)
    {
        if (_fallbackStopFailed)
            return;

        _fallbackStopFailed = true;
        await NotifyAsync(OnFallbackStopFailedAsync, $"The fallback for {Name} could not be stopped ({error.Message}). "
            + "If it is still running next to the main service, both could do the same work. Warden keeps trying to stop it.");
    }

    /// <summary>
    /// Watches the fallback while it replaces the main service. If it fails, this is reported once
    /// and Warden keeps trying to start it, with growing pauses between the attempts.
    /// </summary>
    private async Task SuperviseFallbackAsync(HealthStatus status)
    {
        switch (_fallbackChecks.Add(status))
        {
            case CheckResult.Success:
                if (_fallbackChecks.Successes >= _policy.RecoveryThreshold)
                    await HandleStableFallbackAsync();
                break;

            case CheckResult.Failure:
                // Until the threshold is reached, the fallback may still be starting. A known failure needs no more patience.
                if (_fallbackFailureReported || _fallbackChecks.Failures >= _policy.FailureThreshold)
                    await HandleFailedFallbackAsync(status);
                break;
        }
    }

    private async Task HandleStableFallbackAsync()
    {
        _fallbackStarts.Reset();
        _fallbackMayBeRestarted = true;

        if (!_fallbackFailureReported)
            return;

        _fallbackFailureReported = false;
        await NotifyAsync(OnFallbackRecoveredAsync, $"The fallback for {Name} is running again.");
    }

    private async Task HandleFailedFallbackAsync(HealthStatus status)
    {
        await ReportFallbackFailureAsync($"The fallback for {Name} is down (status: {status}).");

        if (!_fallbackStarts.IsDue)
            return;

        // If the fallback is running but hangs, starting it would have no effect, so it is stopped first. This happens
        // only once, and only if it was stable before. Otherwise, it may still be starting, or the cause is elsewhere.
        bool hangs = status is not (HealthStatus.Stopped or HealthStatus.Paused);
        if (hangs && _fallbackMayBeRestarted)
        {
            _fallbackMayBeRestarted = false;
            await TryAsync("stop fallback target", () => _fallbackTarget.StopAsync());
        }

        await TryStartFallbackAsync();
    }

    /// <summary>
    /// Tries to start the fallback and counts the attempt for the pauses between attempts.
    /// </summary>
    private Task<Exception?> TryStartFallbackAsync()
    {
        _fallbackStarts.RegisterAttempt();
        return TryAsync("start fallback target", () => _fallbackTarget.StartAsync());
    }

    private Task ReportFallbackStartFailureAsync(Exception error)
        => ReportFallbackFailureAsync($"The fallback for {Name} could not be started ({error.Message}).");

    /// <summary>
    /// Reports a failure of the fallback, but only once until it is stable again or the next failover begins.
    /// </summary>
    private async Task ReportFallbackFailureAsync(string reason)
    {
        if (_fallbackFailureReported)
            return;

        _fallbackFailureReported = true;
        string nextStep = _fallbackTarget.IsObserveOnly
            ? "Warden can only check the fallback, not start it."
            : "Warden keeps trying to start the fallback.";
        await NotifyAsync(OnFallbackFailedAsync, $"{reason} The service may be unavailable. {nextStep}");
    }

    /// <summary>
    /// Runs an operation on a target. An error is reported and returned instead of thrown, so the next steps still run.
    /// </summary>
    private async Task<Exception?> TryAsync(string operation, Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception ex)
        {
            await ReportOperationFailedAsync($"Failed to {operation} for '{Name}': {ex.Message}");
            return ex;
        }
    }

    private Task ReportOperationFailedAsync(string message) => NotifyAsync(OnOperationFailedAsync, message, reportErrors: false);

    /// <summary>
    /// Calls the handlers one after another. A handler that fails affects neither the others nor the caller.
    /// Its error is reported, except for handlers that report errors themselves.
    /// </summary>
    private async Task NotifyAsync(Func<PairStateMachine, string, Task>? handlers, string message, bool reportErrors = true)
    {
        foreach (Func<PairStateMachine, string, Task> handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                await handler(this, message);
            }
            catch (Exception ex)
            {
                if (reportErrors)
                    await ReportOperationFailedAsync($"A notification for '{Name}' failed: {ex.Message}");
            }
        }
    }
}
