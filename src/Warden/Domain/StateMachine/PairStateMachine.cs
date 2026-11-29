using Stateless;
using Warden.Domain.Monitoring;

namespace Warden.Domain.StateMachine;

/// <summary>
/// Represents the state machine that manages the lifecycle of a main and fallback monitor target pair.
/// It handles health checks, failovers, and recovery processes.
/// </summary>
public class PairStateMachine
{
    /// <summary>
    /// Failed checks in a row before the fallback takes over, unless configured otherwise.
    /// </summary>
    public const int DefaultFailureThreshold = 3;

    /// <summary>
    /// Successful checks in a row in Recovering before the pair is healthy again, unless configured otherwise.
    /// </summary>
    public const int DefaultRecoveryThreshold = 2;

    private readonly StateMachine<PairState, PairTrigger> _machine;
    private readonly IMonitorTarget _mainTarget;
    private readonly IMonitorTarget _fallbackTarget;
    private readonly int _failureThreshold;
    private readonly int _recoveryThreshold;
    private readonly CheckStreak _mainChecks = new();
    private readonly CheckStreak _fallbackChecks = new();
    private readonly RetryBackoff _fallbackStarts;
    private bool _fallbackFailureReported;

    public string Name { get; }
    public PairState CurrentState => _machine.State;
    public HealthStatus? LastMainHealth { get; private set; }
    public HealthStatus? LastFallbackHealth { get; private set; }

    public event Func<PairStateMachine, string, Task>? OnMainServiceCrashedAsync;
    public event Func<PairStateMachine, string, Task>? OnMainServiceRecoveredAsync;
    public event Func<PairStateMachine, string, Task>? OnFallbackFailedAsync;
    public event Func<PairStateMachine, string, Task>? OnFallbackRecoveredAsync;
    public event Func<PairStateMachine, string, Task>? OnOperationFailedAsync;

    /// <summary>
    /// Initializes a new instance of the PairStateMachine class and configures its state transitions.
    /// </summary>
    /// <param name="name">The unique name of the pair.</param>
    /// <param name="mainTarget">The target that normally does the work.</param>
    /// <param name="fallbackTarget">The target that takes over when the main target fails.</param>
    /// <param name="failureThreshold">Failed checks in a row before the fallback takes over.</param>
    /// <param name="recoveryThreshold">Successful checks in a row in Recovering before the pair is healthy again.</param>
    /// <param name="timeProvider">Clock for the pauses between start attempts. Only tests need to replace it.</param>
    public PairStateMachine(string name, IMonitorTarget mainTarget, IMonitorTarget fallbackTarget,
        int failureThreshold = DefaultFailureThreshold, int recoveryThreshold = DefaultRecoveryThreshold, TimeProvider? timeProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(failureThreshold, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(recoveryThreshold, 1);

        Name = name;
        _mainTarget = mainTarget;
        _fallbackTarget = fallbackTarget;
        _failureThreshold = failureThreshold;
        _recoveryThreshold = recoveryThreshold;
        _fallbackStarts = new RetryBackoff(timeProvider ?? TimeProvider.System);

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

        // 4. FallbackActive: The main service has an issue.
        // On entry, the defective main service is stopped and the fallback is spun up.
        _machine.Configure(PairState.FallbackActive)
            .OnEntryAsync(FailOverAsync)
            // As soon as the main service reports OK again, initiate recovery.
            .Permit(PairTrigger.HealthCheckOk, PairState.Recovering);

        // 5. Recovering: The transitional phase. The main service is reporting back.
        // Start the main service (if not already done) and wait to see if it remains stable.
        _machine.Configure(PairState.Recovering)
            .OnEntryAsync(async () =>
            {
                _mainChecks.Reset(); // Only checks made in this state count towards the recovery.
                await _mainTarget.StartAsync();
            })
            // If it remains stable for enough checks in a row, go back to Healthy.
            .Permit(PairTrigger.RecoveryConfirmed, PairState.Healthy)
            // A single failed check aborts the recovery. The fallback is still running.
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

        bool fallbackWasActive = _machine.State == PairState.FallbackActive;

        switch (status)
        {
            case HealthStatus.Running:
                await HandleSuccessfulCheckAsync();
                break;

            case HealthStatus.Stopped:
            case HealthStatus.Paused:
            case HealthStatus.Crashed:
                await HandleFailedCheckAsync();
                break;
        }

        // Only if the fallback was already active, its status was measured after it had been started.
        if (fallbackWasActive && _machine.State == PairState.FallbackActive)
            await SuperviseFallbackAsync(fallbackStatus);
    }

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
    /// Brings Degraded back to Healthy and starts the recovery in FallbackActive.
    /// Recovering only ends after enough successful checks in a row.
    /// </summary>
    private async Task HandleSuccessfulCheckAsync()
    {
        _mainChecks.AddSuccess();

        if (_machine.CanFire(PairTrigger.HealthCheckOk))
            await _machine.FireAsync(PairTrigger.HealthCheckOk);
        else if (_mainChecks.Successes >= _recoveryThreshold && _machine.CanFire(PairTrigger.RecoveryConfirmed))
            await _machine.FireAsync(PairTrigger.RecoveryConfirmed);
    }

    /// <summary>
    /// Turns Healthy into Degraded and sends Recovering straight back to FallbackActive.
    /// Degraded only leads to a failover after enough failed checks in a row.
    /// </summary>
    private async Task HandleFailedCheckAsync()
    {
        _mainChecks.AddFailure();

        if (_machine.CanFire(PairTrigger.HealthCheckFailed))
            await _machine.FireAsync(PairTrigger.HealthCheckFailed);

        if (_mainChecks.Failures >= _failureThreshold && _machine.CanFire(PairTrigger.DegradedThresholdReached))
            await _machine.FireAsync(PairTrigger.DegradedThresholdReached);
    }

    /// <summary>
    /// Stops the main service and starts the fallback. Notifications come last, so they cannot delay the switch.
    /// </summary>
    private async Task FailOverAsync()
    {
        await TryAsync("stop main target", () => _mainTarget.StopAsync());

        _fallbackChecks.Reset();
        _fallbackStarts.Reset();
        _fallbackFailureReported = false;
        Exception? startError = await TryStartFallbackAsync();

        string result = startError is null ? "has been started" : "could not be started";
        await NotifyAsync(OnMainServiceCrashedAsync, $"The main service for {Name} failed. The fallback {result}.");

        if (startError is not null)
            await ReportFallbackFailureAsync($"The fallback for {Name} could not be started ({startError.Message}).");
    }

    /// <summary>
    /// Stops the fallback, because the main service is stable again.
    /// </summary>
    private async Task CompleteRecoveryAsync()
    {
        await TryAsync("stop fallback target", () => _fallbackTarget.StopAsync());
        await NotifyAsync(OnMainServiceRecoveredAsync, $"The main service for {Name} has recovered.");
    }

    /// <summary>
    /// Watches the fallback while it replaces the main service. If it fails, this is reported once
    /// and Warden keeps trying to start it, with growing pauses between the attempts.
    /// </summary>
    private async Task SuperviseFallbackAsync(HealthStatus status)
    {
        switch (status)
        {
            case HealthStatus.Running:
                _fallbackChecks.AddSuccess();
                if (_fallbackChecks.Successes >= _recoveryThreshold)
                    await HandleStableFallbackAsync();
                break;

            case HealthStatus.Stopped:
            case HealthStatus.Paused:
            case HealthStatus.Crashed:
                _fallbackChecks.AddFailure();
                // Until the threshold is reached, the fallback may still be starting. A known failure needs no more patience.
                if (_fallbackFailureReported || _fallbackChecks.Failures >= _failureThreshold)
                    await HandleFailedFallbackAsync(status);
                break;
        }
    }

    private async Task HandleStableFallbackAsync()
    {
        _fallbackStarts.Reset();

        if (!_fallbackFailureReported)
            return;

        _fallbackFailureReported = false;
        await NotifyAsync(OnFallbackRecoveredAsync, $"The fallback for {Name} is running again.");
    }

    private async Task HandleFailedFallbackAsync(HealthStatus status)
    {
        await ReportFallbackFailureAsync($"The fallback for {Name} is down (status: {status}).");

        if (_fallbackStarts.IsDue)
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

    /// <summary>
    /// Reports a failure of the fallback, but only once until it is stable again or the next failover begins.
    /// </summary>
    private async Task ReportFallbackFailureAsync(string reason)
    {
        if (_fallbackFailureReported)
            return;

        _fallbackFailureReported = true;
        await NotifyAsync(OnFallbackFailedAsync, $"{reason} The service may be unavailable. Warden keeps trying to start the fallback.");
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
