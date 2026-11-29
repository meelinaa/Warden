using Stateless;
using Warden.Domain.Monitoring;

namespace Warden.Domain.StateMachine;

/// <summary>
/// Represents the state machine that manages the lifecycle of a main and fallback monitor target pair.
/// It handles health checks, failovers, and recovery processes. <see cref="FallbackController"/> takes care of the fallback.
/// </summary>
public class PairStateMachine
{
    private readonly StateMachine<PairState, PairTrigger> _machine;
    private readonly IMonitorTarget _mainTarget;
    private readonly IMonitorTarget _fallbackTarget;
    private readonly PairPolicy _policy;
    private readonly TimeProvider _timeProvider;
    private readonly FallbackController _fallback;
    private readonly CheckStreak _mainChecks;
    private readonly RecoverySchedule _recoverySchedule;
    private bool _recoveryStartedByWarden;
    private bool _recoveryFailureReported;
    private Exception? _mainStartError;
    private HealthStatus? _mainHealth;
    private HealthStatus? _fallbackHealth;
    private DateTimeOffset? _lastCheckedAt;
    private DateTimeOffset _stateChangedAt;
    private PairSnapshot _snapshot;

    public string Name { get; }

    /// <summary>
    /// The current status. Other threads may read it at any time, for example the API.
    /// Whoever needs several values has to take them from the same snapshot, because it may be replaced in between.
    /// </summary>
    public PairSnapshot Snapshot => Volatile.Read(ref _snapshot);

    public PairState CurrentState => Snapshot.State;
    public HealthStatus? LastMainHealth => Snapshot.MainHealth;
    public HealthStatus? LastFallbackHealth => Snapshot.FallbackHealth;

    public event Func<PairStateMachine, string, Task>? OnMainServiceCrashedAsync;
    public event Func<PairStateMachine, string, Task>? OnMainServiceRecoveredAsync;
    public event Func<PairStateMachine, string, Task>? OnRecoveryFailedAsync;
    public event Func<PairStateMachine, string, Task>? OnFallbackFailedAsync;
    public event Func<PairStateMachine, string, Task>? OnFallbackRecoveredAsync;
    public event Func<PairStateMachine, string, Task>? OnFallbackStoppedAsync;
    public event Func<PairStateMachine, string, Task>? OnFallbackStopFailedAsync;
    public event Func<PairStateMachine, string, Task>? OnOperationFailedAsync;
    public event Func<PairStateMachine, string, Task>? OnStateChangedAsync;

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

        _timeProvider = timeProvider ?? TimeProvider.System;
        _mainChecks = new CheckStreak(_policy.PendingTimeout, _timeProvider);
        _recoverySchedule = new RecoverySchedule(_timeProvider, _policy.RecoveryDelay);
        _fallback = new FallbackController(name, fallbackTarget, _policy, _timeProvider, TryAsync)
        {
            OnFailedAsync = message => NotifyAsync(OnFallbackFailedAsync, message),
            OnRecoveredAsync = message => NotifyAsync(OnFallbackRecoveredAsync, message),
            OnStoppedAsync = message => NotifyAsync(OnFallbackStoppedAsync, message),
            OnStopFailedAsync = message => NotifyAsync(OnFallbackStopFailedAsync, message)
        };

        _machine = new StateMachine<PairState, PairTrigger>(PairState.Startup);
        _stateChangedAt = _timeProvider.GetUtcNow();
        _snapshot = CreateSnapshot();

        // This happens before the actions of the new state, so a long failover is visible from the beginning.
        _machine.OnTransitionedAsync(async transition =>
        {
            _stateChangedAt = _timeProvider.GetUtcNow();
            UpdateSnapshot();
            await NotifyAsync(OnStateChangedAsync, $"The state has changed from {transition.Source} to {transition.Destination}.");
        });

        // Without a fallback, nothing can replace the main service.
        PairState outageState = fallbackTarget.IsNone ? PairState.MainDown : PairState.FallbackActive;

        // 1. Startup: Nothing is known about the main service yet, or it is still starting.
        // The first result decides. "Initialized" is fired after a successful check.
        _machine.Configure(PairState.Startup)
            .Permit(PairTrigger.Initialized, PairState.Healthy)
            .Permit(PairTrigger.HealthCheckFailed, PairState.Degraded);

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
            .Permit(PairTrigger.DegradedThresholdReached, outageState);

        // 4. FallbackActive: The fallback replaces the main service. Without a fallback, this state is called MainDown.
        _machine.Configure(outageState)
            .OnEntryFromAsync(PairTrigger.DegradedThresholdReached, FailOverAsync)
            .OnEntryFromAsync(PairTrigger.HealthCheckFailed, AbortRecoveryAsync)
            .OnEntryFromAsync(PairTrigger.RecoveryCancelled, () => TryAsync("stop main target", () => _mainTarget.StopAsync()))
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
            .Permit(PairTrigger.HealthCheckFailed, outageState)
            .Permit(PairTrigger.RecoveryCancelled, outageState);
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
        HealthStatus fallbackStatus = await CheckAsync(_fallbackTarget, "fallback", ct);

        // Safety net: results from the moment Warden is stopping must never cause a failover.
        ct.ThrowIfCancellationRequested();

        _mainHealth = status;
        _fallbackHealth = _fallbackTarget.IsNone ? null : fallbackStatus;
        _lastCheckedAt = _timeProvider.GetUtcNow();

        CheckResult mainResult = _mainChecks.Add(status);
        if (mainResult == CheckResult.Success && _machine.CanFire(PairTrigger.Initialized))
            await _machine.FireAsync(PairTrigger.Initialized);

        PairState previousState = _machine.State;
        switch (mainResult)
        {
            case CheckResult.Success:
                await HandleSuccessfulCheckAsync();
                break;

            case CheckResult.Failure:
                await HandleFailedCheckAsync();
                break;
        }

        UpdateSnapshot();

        // After a switch, the status of the fallback is out of date.
        if (_machine.State != previousState)
            return;

        switch (previousState)
        {
            case PairState.Healthy when IsMainStable:
                await _fallback.StopIfRunningAsync(fallbackStatus);
                break;

            case PairState.FallbackActive or PairState.Recovering when !IsComingBack(mainResult, status):
                await _fallback.SuperviseAsync(fallbackStatus);
                break;
        }
    }

    /// <summary>
    /// Has to be called when Warden is stopped. During a recovery, both services are running. Without supervision,
    /// they could do the same work, so Warden stops the main service again. It does not do this if someone else
    /// has started the main service, or if the fallback is not running or cannot be started by Warden.
    /// </summary>
    public async Task ShutDownAsync()
    {
        bool isFallbackRunning = _fallbackHealth == HealthStatus.Running && !_fallbackTarget.IsObserveOnly;

        if (_recoveryStartedByWarden && isFallbackRunning && _machine.CanFire(PairTrigger.RecoveryCancelled))
            await _machine.FireAsync(PairTrigger.RecoveryCancelled);
    }

    private void UpdateSnapshot() => Volatile.Write(ref _snapshot, CreateSnapshot());

    private PairSnapshot CreateSnapshot() => new(_machine.State, _stateChangedAt, _mainHealth, _fallbackHealth, _lastCheckedAt);

    /// <summary>
    /// True after enough successful checks of the main service in a row.
    /// </summary>
    private bool IsMainStable => _mainChecks.Successes >= _policy.RecoveryThreshold;

    /// <summary>
    /// True if Warden may try to start the main service now. Without a working fallback, this is urgent.
    /// </summary>
    private bool IsRecoveryDue => _policy.AutomaticRecovery && !_mainTarget.IsObserveOnly
        && _recoverySchedule.IsDue(isUrgent: !_fallback.IsAvailable);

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
    /// Turns Startup or Healthy into Degraded. Degraded leads to a failover after enough failed checks in a row.
    /// After the failover, Warden starts the main service again when it is due. If that does not work, it goes back.
    /// </summary>
    private async Task HandleFailedCheckAsync()
    {
        switch (_machine.State)
        {
            case PairState.FallbackActive or PairState.MainDown when IsRecoveryDue:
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
        Exception? fallbackError = await _fallback.StartForFailoverAsync(_fallbackHealth);

        _recoverySchedule.RegisterFailure();
        _recoveryFailureReported = false;

        string fallbackResult = _fallbackTarget.IsNone ? "There is no fallback."
            : _fallbackTarget.IsObserveOnly ? "There is no fallback that Warden can start."
            : fallbackError is null ? "The fallback has been started."
            : "The fallback could not be started.";
        await NotifyAsync(OnMainServiceCrashedAsync, $"The main service for {Name} failed. {fallbackResult} {DescribeWayBack()}");

        if (fallbackError is not null)
            await _fallback.ReportStartFailureAsync(fallbackError);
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
            ? $"It is not healthy (status: {_mainHealth})."
            : $"It could not be started ({_mainStartError.Message}).";

        await TryAsync("stop main target", () => _mainTarget.StopAsync());
        Exception? fallbackError = await _fallback.EnsureStartedAsync();

        _recoverySchedule.RegisterFailure();
        await ReportRecoveryFailureAsync(reason);

        if (fallbackError is not null)
            await _fallback.ReportStartFailureAsync(fallbackError);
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
    /// Stops the fallback, because the main service is stable again. Services that depend on the main service
    /// are started again. If this fails, the recovery was still successful, but the admin has to know.
    /// </summary>
    private async Task CompleteRecoveryAsync()
    {
        _recoverySchedule.RegisterRecovery();

        Exception? stopError = await _fallback.TryStopAsync();
        Exception? dependentsError = await TryAsync("start dependents of main target", () => _mainTarget.StartDependentsAsync());

        string problem = dependentsError is null ? "" : $" {dependentsError.Message}";
        await NotifyAsync(OnMainServiceRecoveredAsync, $"The main service for {Name} has recovered.{problem}");

        if (stopError is not null)
            await _fallback.ReportStopFailureAsync(stopError);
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
