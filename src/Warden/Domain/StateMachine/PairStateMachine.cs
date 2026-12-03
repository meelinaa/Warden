using System.Diagnostics.CodeAnalysis;
using Stateless;
using Warden.Domain.Monitoring;

namespace Warden.Domain.StateMachine;

/// <summary>
/// Represents the state machine that manages the lifecycle of a main and fallback monitor target pair.
/// It handles health checks, failovers, and recovery processes. <see cref="FallbackController"/> takes care of the fallback.
/// </summary>
public class PairStateMachine
{
    private static readonly TimeSpan MaintenanceReminderInterval = TimeSpan.FromHours(24);

    private readonly StateMachine<PairState, PairTrigger> _machine;
    private readonly IMonitorTarget _mainTarget;
    private readonly IMonitorTarget _fallbackTarget;
    private readonly PairPolicy _policy;
    private readonly TimeProvider _timeProvider;
    private readonly CheckStreak _mainChecks;
    private FallbackController _fallback;
    private RecoverySchedule _recoverySchedule;
    private bool _recoveryStartedByWarden;
    private bool _recoveryFailureReported;
    private Exception? _mainStartError;
    private HealthStatus? _mainHealth;
    private HealthStatus? _fallbackHealth;
    private DateTimeOffset? _lastCheckedAt;
    private DateTimeOffset _stateChangedAt;
    private string _reason = "";
    private TimeSpan _nextMaintenanceReminder;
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

    /// <summary>
    /// What has to be saved for a restart of Warden. Only the monitoring loop may use it.
    /// </summary>
    public PairCheckpoint Checkpoint => new(_machine.State, _stateChangedAt)
    {
        IsRecoveryFailureReported = _recoveryFailureReported,
        IsFallbackFailureReported = _fallback.IsFailureReported,
        IsFallbackStopFailureReported = _fallback.IsStopFailureReported
    };

    /// <summary>
    /// How often Warden has tried to start or stop something. Only the monitoring loop may use it.
    /// </summary>
    public int OperationCount { get; private set; }

    /// <summary>
    /// Reports everything that happens to the pair. The handlers are called one after another, and Warden waits for them.
    /// </summary>
    public event Func<PairEvent, Task>? OnEventAsync;

    /// <summary>
    /// Initializes a new instance of the PairStateMachine class and configures its state transitions.
    /// </summary>
    /// <param name="name">The unique name of the pair.</param>
    /// <param name="mainTarget">The target that normally does the work.</param>
    /// <param name="fallbackTarget">The target that takes over when the main target fails.</param>
    /// <param name="policy">Defines when the pair switches. Without it, the default values apply.</param>
    /// <param name="timeProvider">Clock for time limits and pauses. Only tests need to replace it.</param>
    /// <param name="checkpoint">What was saved before a restart of Warden. Without it, the pair begins from the start.</param>
    public PairStateMachine(string name, IMonitorTarget mainTarget, IMonitorTarget fallbackTarget,
        PairPolicy? policy = null, TimeProvider? timeProvider = null, PairCheckpoint? checkpoint = null)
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
        ForgetOutages();

        // Without a fallback, nothing can replace the main service.
        PairState outageState = fallbackTarget.IsNone ? PairState.MainDown : PairState.FallbackActive;

        _machine = new StateMachine<PairState, PairTrigger>(GetInitialState(checkpoint, outageState));
        _stateChangedAt = _timeProvider.GetUtcNow();
        if (checkpoint is not null)
            Restore(checkpoint);
        _snapshot = CreateSnapshot();

        // This happens before the actions of the new state, so a long failover is visible from the beginning.
        _machine.OnTransitionedAsync(async transition =>
        {
            _stateChangedAt = _timeProvider.GetUtcNow();
            UpdateSnapshot();
            await NotifyAsync(new StateChanged(transition.Source, transition.Destination, _stateChangedAt, _reason));
        });

        // 1. Startup: Nothing is known about the main service yet, or it is still starting.
        // The first result decides. "Initialized" is fired after a successful check.
        _machine.Configure(PairState.Startup)
            .OnEntryFromAsync(PairTrigger.MaintenanceEnded, EndMaintenanceAsync)
            .Permit(PairTrigger.Initialized, PairState.Healthy)
            .Permit(PairTrigger.HealthCheckFailed, PairState.Degraded)
            .Permit(PairTrigger.MaintenanceStarted, PairState.Maintenance);

        // 2. Healthy: The normal state. Main service is running, everything is fine.
        // A failed check only leads to Degraded, so a single hiccup never causes a failover.
        _machine.Configure(PairState.Healthy)
            // Only after a recovery, not when a degraded pair becomes healthy again.
            .OnEntryFromAsync(PairTrigger.RecoveryConfirmed, CompleteRecoveryAsync)
            .Permit(PairTrigger.HealthCheckFailed, PairState.Degraded)
            .Permit(PairTrigger.MaintenanceStarted, PairState.Maintenance);

        // 3. Degraded: The last checks failed, but not enough of them in a row for a failover.
        // Nothing is switched yet. A successful check brings the pair back to Healthy.
        _machine.Configure(PairState.Degraded)
            .Permit(PairTrigger.HealthCheckOk, PairState.Healthy)
            .Permit(PairTrigger.DegradedThresholdReached, outageState)
            .Permit(PairTrigger.MaintenanceStarted, PairState.Maintenance);

        // 4. FallbackActive: The fallback replaces the main service. Without a fallback, this state is called MainDown.
        _machine.Configure(outageState)
            .OnEntryFromAsync(PairTrigger.DegradedThresholdReached, FailOverAsync)
            .OnEntryFromAsync(PairTrigger.HealthCheckFailed, AbortRecoveryAsync)
            .OnEntryFromAsync(PairTrigger.RecoveryCancelled, () => TryAsync("stop main target", () => _mainTarget.StopAsync()))
            // Either Warden has started the main service again, or it is running without Warden's help.
            .Permit(PairTrigger.RecoveryStarted, PairState.Recovering)
            .Permit(PairTrigger.HealthCheckOk, PairState.Recovering)
            .Permit(PairTrigger.MaintenanceStarted, PairState.Maintenance);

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
            .Permit(PairTrigger.RecoveryCancelled, outageState)
            .Permit(PairTrigger.MaintenanceStarted, PairState.Maintenance);

        // 6. Maintenance: Someone is working on the services. They are only checked, but neither started nor stopped.
        // Afterwards, the pair begins from the start, because nothing is known about the services any more.
        _machine.Configure(PairState.Maintenance)
            .OnEntryAsync(StartMaintenanceAsync)
            .Permit(PairTrigger.MaintenanceEnded, PairState.Startup);
    }

    /// <summary>
    /// Asynchronously fires a trigger to the state machine.
    /// </summary>
    /// <param name="reason">Why the state changes. Only tests do not need it.</param>
    internal async Task FireAsync(PairTrigger trigger, string reason = "")
    {
        _reason = reason;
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

        if (_machine.State == PairState.Maintenance)
        {
            UpdateSnapshot();
            await RemindOfMaintenanceAsync();
            return;
        }

        CheckResult mainResult = _mainChecks.Add(status);
        if (mainResult == CheckResult.Success && _machine.CanFire(PairTrigger.Initialized))
            await FireAsync(PairTrigger.Initialized, "The main service is running.");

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
    /// Starts or ends the maintenance mode. Has to be called before every tick.
    /// </summary>
    public async Task SetMaintenanceAsync(bool isActive)
    {
        if (isActive && _machine.CanFire(PairTrigger.MaintenanceStarted))
        {
            await CancelRecoveryAsync("The maintenance mode has been turned on, so Warden ends the recovery.");
            await FireAsync(PairTrigger.MaintenanceStarted, "The maintenance mode has been turned on.");
        }
        else if (!isActive && _machine.CanFire(PairTrigger.MaintenanceEnded))
        {
            await FireAsync(PairTrigger.MaintenanceEnded, "The maintenance mode has been turned off.");
        }
    }

    /// <summary>
    /// Has to be called when Warden is stopped, because nobody supervises the services after that.
    /// </summary>
    public Task ShutDownAsync() => CancelRecoveryAsync("Warden is being stopped, so it ends the recovery.");

    /// <summary>
    /// After a restart, an outage or a maintenance goes on. A recovery is repeated, because nobody knows
    /// whether the main service is still stable. Otherwise, the first checks decide.
    /// </summary>
    private static PairState GetInitialState(PairCheckpoint? checkpoint, PairState outageState) => checkpoint?.State switch
    {
        PairState.FallbackActive or PairState.MainDown or PairState.Recovering => outageState,
        PairState.Maintenance => PairState.Maintenance,
        _ => PairState.Startup
    };

    /// <summary>
    /// Continues from the checkpoint after a restart of Warden.
    /// </summary>
    private void Restore(PairCheckpoint checkpoint)
    {
        _recoveryFailureReported = checkpoint.IsRecoveryFailureReported;
        _fallback.IsFailureReported = checkpoint.IsFallbackFailureReported;
        _fallback.IsStopFailureReported = checkpoint.IsFallbackStopFailureReported;

        if (_machine.State == PairState.Startup)
            return;

        if (_machine.State == checkpoint.State)
            _stateChangedAt = checkpoint.StateChangedAt;

        if (_machine.State == PairState.Maintenance)
            _nextMaintenanceReminder = GetNextMaintenanceReminder();
        else
            _recoverySchedule.RegisterFailure(); // Like after a failover, the first recovery has to wait.
    }

    /// <summary>
    /// During a recovery, both services are running. Without supervision, they could do the same work, so Warden stops
    /// the main service again. It does not do this if someone else has started the main service, or if the fallback
    /// is not running or cannot be started by Warden.
    /// </summary>
    private async Task CancelRecoveryAsync(string reason)
    {
        bool isFallbackRunning = _fallbackHealth == HealthStatus.Running && !_fallbackTarget.IsObserveOnly;

        if (_recoveryStartedByWarden && isFallbackRunning && _machine.CanFire(PairTrigger.RecoveryCancelled))
            await FireAsync(PairTrigger.RecoveryCancelled, reason);
    }

    private Task StartMaintenanceAsync()
    {
        _nextMaintenanceReminder = GetNextMaintenanceReminder();

        return NotifyAsync(new MaintenanceChanged(
            $"{Name} is in maintenance mode. Warden still checks its services, but neither starts nor stops them, so there is no failover."));
    }

    /// <summary>
    /// Reports every 24 hours that the maintenance is still active, so nobody forgets it.
    /// </summary>
    private async Task RemindOfMaintenanceAsync()
    {
        TimeSpan duration = MaintenanceDuration;
        if (duration < _nextMaintenanceReminder)
            return;

        _nextMaintenanceReminder = GetNextMaintenanceReminder();
        await NotifyAsync(new MaintenanceChanged($"{Name} has been in maintenance mode for {duration.TotalHours:0} hours. There is still no failover."));
    }

    /// <summary>
    /// How long the current maintenance has lasted. Unlike a timestamp, this also works after a restart.
    /// </summary>
    private TimeSpan MaintenanceDuration => _timeProvider.GetUtcNow() - _stateChangedAt;

    /// <summary>
    /// Returns after which duration the next reminder follows. If the clock was set back, this is not earlier than after the first day.
    /// </summary>
    private TimeSpan GetNextMaintenanceReminder()
        => MaintenanceReminderInterval * (Math.Max(0, Math.Floor(MaintenanceDuration / MaintenanceReminderInterval)) + 1);

    private Task EndMaintenanceAsync()
    {
        ForgetOutages();
        _mainTarget.ForgetDependents();
        _fallbackTarget.ForgetDependents();

        return NotifyAsync(new MaintenanceChanged($"The maintenance of {Name} has ended. Warden starts and stops its services again if necessary."));
    }

    /// <summary>
    /// Forgets all earlier outages, so the pair behaves as if Warden had just been started.
    /// </summary>
    [MemberNotNull(nameof(_fallback), nameof(_recoverySchedule))]
    private void ForgetOutages()
    {
        _mainChecks.Reset();
        _recoverySchedule = new RecoverySchedule(_timeProvider, _policy.RecoveryDelay);
        _fallback = new FallbackController(Name, _fallbackTarget, _policy, _timeProvider, TryAsync, NotifyAsync);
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
            await NotifyAsync(new OperationFailed($"Health check of the {role} target for '{Name}' failed: {ex.Message}"));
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
        {
            await FireAsync(PairTrigger.HealthCheckOk, _machine.State == PairState.Degraded
                ? "The main service is healthy again."
                : "The main service is running again, although Warden has not started it.");
        }
        else if (IsMainStable && _machine.CanFire(PairTrigger.RecoveryConfirmed))
        {
            await FireAsync(PairTrigger.RecoveryConfirmed, $"The main service is stable. It has passed {DescribeChecks(_mainChecks.Successes)}.");
        }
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

        string reason = $"The main service failed {DescribeChecks(_mainChecks.Failures)} (status: {_mainHealth}).";

        if (_machine.CanFire(PairTrigger.HealthCheckFailed))
        {
            await FireAsync(PairTrigger.HealthCheckFailed, _machine.State == PairState.Recovering
                ? $"The return to the main service failed. {DescribeFailedRecovery()}"
                : reason);
        }

        if (_mainChecks.Failures >= _policy.FailureThreshold && _machine.CanFire(PairTrigger.DegradedThresholdReached))
            await FireAsync(PairTrigger.DegradedThresholdReached, reason);
    }

    private static string DescribeChecks(int count) => count == 1 ? "1 check" : $"{count} checks in a row";

    private string DescribeFailedRecovery() => _mainStartError is null
        ? $"It is not healthy (status: {_mainHealth})."
        : $"It could not be started ({_mainStartError.Message}).";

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
        await NotifyAsync(new MainServiceCrashed($"The main service for {Name} failed. {fallbackResult} {DescribeWayBack()}"));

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
        await FireAsync(PairTrigger.RecoveryStarted, _mainStartError is null
            ? "Warden has started the main service again."
            : $"Warden has tried to start the main service again ({_mainStartError.Message}).");
    }

    /// <summary>
    /// Stops the main service, because it failed again during the recovery, and makes sure that the fallback is running.
    /// </summary>
    private async Task AbortRecoveryAsync()
    {
        await TryAsync("stop main target", () => _mainTarget.StopAsync());
        Exception? fallbackError = await _fallback.EnsureStartedAsync();

        _recoverySchedule.RegisterFailure();
        await ReportRecoveryFailureAsync();

        if (fallbackError is not null)
            await _fallback.ReportStartFailureAsync(fallbackError);
    }

    /// <summary>
    /// Reports a failed recovery. Warden may need many attempts, so it only reports its first failed attempt in an outage.
    /// Whoever starts the main service by hand is always informed.
    /// </summary>
    private async Task ReportRecoveryFailureAsync()
    {
        string message = $"The return to the main service for {Name} failed. {DescribeFailedRecovery()}";
        await NotifyAsync(new OperationFailed(message));

        if (_recoveryStartedByWarden && _recoveryFailureReported)
            return;

        _recoveryFailureReported = true;
        string note = _recoveryStartedByWarden ? " Further failed attempts are only logged." : "";
        await NotifyAsync(new RecoveryFailed($"{message} {DescribeWayBack()}{note}"));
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
                + "turn on the maintenance mode first, then stop the fallback, start the main service and turn it off again.";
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
        await NotifyAsync(new MainServiceRecovered($"The main service for {Name} has recovered.{problem}"));

        if (stopError is not null)
            await _fallback.ReportStopFailureAsync(stopError);
    }

    /// <summary>
    /// Runs an operation on a target. An error is reported and returned instead of thrown, so the next steps still run.
    /// </summary>
    private async Task<Exception?> TryAsync(string operation, Func<Task> action)
    {
        OperationCount++;
        try
        {
            await action();
            return null;
        }
        catch (Exception ex)
        {
            await NotifyAsync(new OperationFailed($"Failed to {operation} for '{Name}': {ex.Message}"));
            return ex;
        }
    }

    /// <summary>
    /// Calls the handlers one after another. A handler that fails affects neither the others nor the caller.
    /// Its error is reported, but only once. Otherwise, a handler that always fails would be called forever.
    /// </summary>
    private async Task NotifyAsync(PairEvent pairEvent)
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
                    await NotifyAsync(new OperationFailed($"A notification for '{Name}' failed: {ex.Message}"));
            }
        }
    }
}
