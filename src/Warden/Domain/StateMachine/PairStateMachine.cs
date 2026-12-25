using Stateless;
using Stateless.Reflection;
using Warden.Domain.Monitoring;

namespace Warden.Domain.StateMachine;

/// <summary>
/// Represents the state machine that manages the lifecycle of a main and fallback monitor target pair.
/// It decides when the pair switches. <see cref="ServiceSwitcher"/> performs the switch, <see cref="MainServiceController"/>
/// takes care of the main service and <see cref="FallbackController"/> of the fallback.
/// </summary>
public class PairStateMachine
{
    private readonly StateMachine<PairState, PairTrigger> _machine;
    private readonly IMonitorTarget _mainTarget;
    private readonly IMonitorTarget _fallbackTarget;
    private readonly string _targets;
    private readonly TimeProvider _timeProvider;
    private readonly PairReporter _reporter;
    private readonly MainServiceController _main;
    private readonly FallbackController _fallback;
    private readonly ServiceSwitcher _switcher;
    private readonly MaintenanceReminder _maintenanceReminder;
    private DateTimeOffset? _lastCheckedAt;
    private DateTimeOffset _stateChangedAt;
    private string _reason = "";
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
        Targets = _targets,
        MaintenanceReportedAt = _machine.State == PairState.Maintenance ? _maintenanceReminder.LastReportAt : null,
        IsMainStartedByWarden = _main.IsStartedByWarden,
        IsRecoveryFailureReported = _main.IsRecoveryFailureReported,
        IsFallbackFailureReported = _fallback.IsFailureReported,
        IsFallbackStopFailureReported = _fallback.IsStopFailureReported
    };

    /// <summary>
    /// How often Warden has tried to start or stop something. Only the monitoring loop may use it.
    /// </summary>
    public int OperationCount => _reporter.OperationCount;

    /// <summary>
    /// Reports everything that happens to the pair. The handlers are called one after another, and Warden waits for them.
    /// </summary>
    public event Func<PairEvent, Task>? OnEventAsync
    {
        add => _reporter.OnEventAsync += value;
        remove => _reporter.OnEventAsync -= value;
    }

    /// <summary>
    /// Initializes a new instance of the PairStateMachine class and configures its state transitions.
    /// </summary>
    /// <param name="name">The unique name of the pair.</param>
    /// <param name="mainTarget">The target that normally does the work.</param>
    /// <param name="fallbackTarget">The target that takes over when the main target fails.</param>
    /// <param name="policy">Defines when the pair switches. Without it, the default values apply.</param>
    /// <param name="timeProvider">Clock for time limits and pauses. Only tests need to replace it.</param>
    /// <param name="checkpoint">What was saved before a restart of Warden. Without it, the pair begins from the start.</param>
    /// <param name="targets">Identifies both targets, so it is noticed if one of them was replaced since the checkpoint.</param>
    public PairStateMachine(string name, IMonitorTarget mainTarget, IMonitorTarget fallbackTarget,
        PairPolicy? policy = null, TimeProvider? timeProvider = null, PairCheckpoint? checkpoint = null, string targets = "")
    {
        policy ??= PairPolicy.Default;
        ArgumentOutOfRangeException.ThrowIfLessThan(policy.FailureThreshold, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(policy.RecoveryThreshold, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(policy.PendingTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(policy.RecoveryDelay, TimeSpan.Zero);

        Name = name;
        _mainTarget = mainTarget;
        _fallbackTarget = fallbackTarget;
        _targets = targets;

        _timeProvider = timeProvider ?? TimeProvider.System;
        _reporter = new PairReporter(name);
        _main = new MainServiceController(name, mainTarget, policy, _timeProvider, _reporter);
        _fallback = new FallbackController(name, fallbackTarget, policy, _timeProvider, _reporter);
        _switcher = new ServiceSwitcher(name, _main, _fallback, _reporter);
        _maintenanceReminder = new MaintenanceReminder(_timeProvider);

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
            await _reporter.NotifyAsync(new StateChanged(transition.Source, transition.Destination, _stateChangedAt, _reason));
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
            .OnEntryFromAsync(PairTrigger.RecoveryConfirmed, _switcher.CompleteRecoveryAsync)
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
            .OnEntryFromAsync(PairTrigger.DegradedThresholdReached, _switcher.FailOverAsync)
            .OnEntryFromAsync(PairTrigger.HealthCheckFailed, _switcher.AbortRecoveryAsync)
            .OnEntryFromAsync(PairTrigger.RecoveryCancelled, _main.StopAsync)
            // Either Warden has started the main service again, or it is running without Warden's help.
            .Permit(PairTrigger.RecoveryStarted, PairState.Recovering)
            .Permit(PairTrigger.HealthCheckOk, PairState.Recovering)
            .Permit(PairTrigger.MaintenanceStarted, PairState.Maintenance);

        // 5. Recovering: The main service has been started, but has to prove that it is stable.
        // Until then, the fallback keeps running, so both services run at the same time.
        _machine.Configure(PairState.Recovering)
            .OnEntry(transition =>
            {
                _main.ResetChecks(); // Only checks made in this state count towards the recovery.
                _main.IsStartedByWarden |= transition.Trigger == PairTrigger.RecoveryStarted;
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
    /// Describes all states and the changes that are allowed between them. Tests compare it with the sketch in the dashboard.
    /// </summary>
    internal StateMachineInfo GetInfo() => _machine.GetInfo();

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
        HealthStatus status = await _reporter.CheckAsync(_mainTarget, "main", ct);
        HealthStatus fallbackStatus = await _reporter.CheckAsync(_fallbackTarget, "fallback", ct);

        // Safety net: results from the moment Warden is stopping must never cause a failover.
        ct.ThrowIfCancellationRequested();

        _main.Health = status;
        _fallback.Health = _fallbackTarget.IsNone ? null : fallbackStatus;
        _lastCheckedAt = _timeProvider.GetUtcNow();

        if (_machine.State == PairState.Maintenance)
        {
            UpdateSnapshot();
            await RemindOfMaintenanceAsync();
            return;
        }

        CheckResult mainResult = _main.AddCheck(status);
        if (mainResult == CheckResult.Success && _machine.CanFire(PairTrigger.Initialized))
            await FireAsync(PairTrigger.Initialized, "The main service is running.");

        // Once the main service is stopped, it no longer counts as started by Warden, even if it stopped late, after a failed attempt to stop it.
        // If it is running again later, it was not Warden that has started it.
        if (status == HealthStatus.Stopped && _machine.State is PairState.FallbackActive or PairState.MainDown)
            _main.IsStartedByWarden = false;

        if (_switcher.MustRepeatFailover)
            _fallback.Observe(fallbackStatus);

        PairState previousState = _machine.State;
        int previousOperations = OperationCount;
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
        if (_machine.State != previousState || OperationCount != previousOperations)
            return;

        switch (previousState)
        {
            case PairState.Healthy when _main.IsStable:
                await _fallback.StopIfRunningAsync(fallbackStatus);
                break;

            case PairState.FallbackActive or PairState.Recovering when !_switcher.MustRepeatFailover && !IsComingBack(mainResult, status):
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
    /// Has to be called when Warden is stopped or the pair is removed, because nobody supervises the services after that.
    /// During a recovery, the main service is stopped again, so only the fallback keeps running.
    /// </summary>
    /// <param name="isRemoved">True if the pair is removed while Warden keeps running. This only changes the reason in the history.</param>
    public Task ShutDownAsync(bool isRemoved = false) => CancelRecoveryAsync(isRemoved
        ? "The pair is being removed, so Warden ends the recovery."
        : "Warden is being stopped, so it ends the recovery.");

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
        // If a service has been replaced by another one, only the state still applies.
        if (checkpoint.Targets != _targets)
            checkpoint = new PairCheckpoint(checkpoint.State, checkpoint.StateChangedAt) { MaintenanceReportedAt = checkpoint.MaintenanceReportedAt };

        _main.IsRecoveryFailureReported = checkpoint.IsRecoveryFailureReported;
        _fallback.IsFailureReported = checkpoint.IsFallbackFailureReported;
        _fallback.IsStopFailureReported = checkpoint.IsFallbackStopFailureReported;

        if (_machine.State == PairState.Startup)
            return;

        if (_machine.State == checkpoint.State)
            _stateChangedAt = checkpoint.StateChangedAt;

        if (_machine.State == PairState.Maintenance)
        {
            _maintenanceReminder.Continue(checkpoint.MaintenanceReportedAt ?? checkpoint.StateChangedAt);
            return;
        }

        _main.IsStartedByWarden = checkpoint.IsMainStartedByWarden;
        _switcher.MustRepeatFailover = true;
    }

    /// <summary>
    /// During a recovery, both services are running. Without supervision, they could do the same work, so Warden stops
    /// the main service again. It does not do this if someone else has started the main service, or if the fallback
    /// is not running or cannot be started by Warden.
    /// </summary>
    private async Task CancelRecoveryAsync(string reason)
    {
        bool isFallbackRunning = _fallback.Health == HealthStatus.Running && !_fallbackTarget.IsObserveOnly;

        if (_main.IsStartedByWarden && isFallbackRunning && _machine.CanFire(PairTrigger.RecoveryCancelled))
            await FireAsync(PairTrigger.RecoveryCancelled, reason);
    }

    private Task StartMaintenanceAsync()
    {
        _maintenanceReminder.RegisterReport();

        return _reporter.NotifyAsync(new MaintenanceChanged(
            $"{Name} is in maintenance mode. Warden still checks its services, but neither starts nor stops them, so there is no failover."));
    }

    /// <summary>
    /// Reports every 24 hours that the maintenance is still active, so nobody forgets it.
    /// </summary>
    private async Task RemindOfMaintenanceAsync()
    {
        if (!_maintenanceReminder.IsDue)
            return;

        _maintenanceReminder.RegisterReport();
        double hours = Math.Max(24, (_timeProvider.GetUtcNow() - _stateChangedAt).TotalHours); // The clock may have been set back.
        await _reporter.NotifyAsync(new MaintenanceChanged($"{Name} has been in maintenance mode for {hours:0} hours. There is still no failover."));
    }

    private Task EndMaintenanceAsync()
    {
        // The pair behaves as if Warden had just been started.
        _main.ForgetOutages();
        _fallback.ForgetOutages();

        return _reporter.NotifyAsync(new MaintenanceChanged($"The maintenance of {Name} has ended. Warden starts and stops its services again if necessary."));
    }

    private void UpdateSnapshot() => Volatile.Write(ref _snapshot, CreateSnapshot());

    private PairSnapshot CreateSnapshot() => new(_machine.State, _stateChangedAt, _main.Health, _fallback.Health, _lastCheckedAt);

    /// <summary>
    /// True if the main service is running or starting. Then the fallback is not supervised, because someone
    /// may have stopped it on purpose to switch back by hand.
    /// </summary>
    private static bool IsComingBack(CheckResult result, HealthStatus status)
        => result == CheckResult.Success
        || (result == CheckResult.Pending && status is HealthStatus.StartPending or HealthStatus.ContinuePending);

    /// <summary>
    /// Brings Degraded back to Healthy. In FallbackActive, the main service is running without Warden's help,
    /// so the recovery begins. Recovering only ends after enough successful checks in a row.
    /// </summary>
    private async Task HandleSuccessfulCheckAsync()
    {
        if (_machine.CanFire(PairTrigger.HealthCheckOk))
        {
            await FireAsync(PairTrigger.HealthCheckOk, _machine.State == PairState.Degraded
                ? "The main service is healthy again."
                : _main.IsStartedByWarden
                    ? "The main service is running, because Warden had already started it before."
                    : "The main service is running again, although Warden has not started it.");
        }
        else if (_main.IsStable && _machine.CanFire(PairTrigger.RecoveryConfirmed))
        {
            await FireAsync(PairTrigger.RecoveryConfirmed, $"The main service is stable. It has passed {_main.DescribePassedChecks()}.");
        }
    }

    /// <summary>
    /// Turns Startup or Healthy into Degraded. Degraded leads to a failover after enough failed checks in a row.
    /// After the failover, Warden starts the main service again when it is due. If that does not work, it goes back.
    /// After a restart of Warden, the failover has to be repeated first.
    /// </summary>
    private async Task HandleFailedCheckAsync()
    {
        switch (_machine.State)
        {
            case PairState.FallbackActive or PairState.MainDown when _switcher.MustRepeatFailover:
                if (_main.HasFailed)
                    await _switcher.RepeatFailoverAsync();
                return;

            // Without a working fallback, this is urgent.
            case PairState.FallbackActive or PairState.MainDown when _main.IsRecoveryDue(isUrgent: !_fallback.IsAvailable):
                await StartRecoveryAsync();
                return;

            // If Warden has just started the main service, it may need some time to become healthy.
            // Otherwise, a single failed check is enough, because the fallback is still running.
            case PairState.Recovering when _main.IsStillStarting:
                return;
        }

        string reason = $"The main service failed {_main.DescribeFailedChecks()}.";

        if (_machine.CanFire(PairTrigger.HealthCheckFailed))
        {
            await FireAsync(PairTrigger.HealthCheckFailed, _machine.State == PairState.Recovering
                ? $"The return to the main service failed. {_main.DescribeFailedRecovery()}"
                : reason);
        }

        if (_main.HasFailed && _machine.CanFire(PairTrigger.DegradedThresholdReached))
            await FireAsync(PairTrigger.DegradedThresholdReached, reason);
    }

    /// <summary>
    /// Starts the main service again, while the fallback keeps running. The next checks show whether this works.
    /// </summary>
    private async Task StartRecoveryAsync()
    {
        Exception? error = await _main.RestartAsync();

        // Even after an error, the checks decide. The main service may only be starting slowly.
        await FireAsync(PairTrigger.RecoveryStarted, error is null
            ? "Warden has started the main service again."
            : $"Warden has tried to start the main service again ({error.Message}).");
    }
}
