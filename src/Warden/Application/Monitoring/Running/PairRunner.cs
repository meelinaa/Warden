using Warden.Application.Notifications;
using Warden.Application.Storage;
using Warden.Domain.StateMachine;

namespace Warden.Application.Monitoring;

/// <summary>
/// Monitors a single pair until Warden is stopped. The events of the pair are logged, changes of its state are added to the history,
/// and the admin is informed about its alerts. After a restart, it continues where it was before.
/// </summary>
public class PairRunner
{
    /// <summary>
    /// How long Warden waits for its emails when it is stopped. This is part of the ShutdownTimeout in HostingSetup.cs.
    /// </summary>
    private static readonly TimeSpan EmailTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Why nobody checks the pair any more. The history shows this time as Startup, because there is no result of a check.
    /// </summary>
    private const string StoppedReason = "Warden has been stopped.";
    private const string RemovedReason = "The pair has been removed.";
    private const string CrashReason = "Warden did not record its stop, for example because of a crash. Until this time, it was certainly running.";

    private readonly PairStateMachine _stateMachine;
    private readonly PairAlerts _alerts;
    private readonly TimeSpan _interval;
    private readonly IMaintenanceMode _maintenanceMode;
    private readonly PairHistory _history;
    private readonly Checkpoints _checkpoints;
    private readonly StatusFeed _feed;
    private readonly string _startReason;
    private readonly ILogger<PairRunner> _logger;
    private readonly TimeProvider _timeProvider;

    /// <param name="interval">How often the pair is checked.</param>
    /// <param name="startReason">Why there is a gap in the history, if the pair was monitored before.</param>
    public PairRunner(PairStateMachine stateMachine, PairAlerts alerts, TimeSpan interval, IMaintenanceMode maintenanceMode,
        PairHistory history, Checkpoints checkpoints, StatusFeed feed, string startReason, ILogger<PairRunner> logger, TimeProvider timeProvider)
    {
        // Zero would check without any pause, a negative value would end the loop after the first check.
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);

        _stateMachine = stateMachine;
        _alerts = alerts;
        _interval = interval;
        _maintenanceMode = maintenanceMode;
        _history = history;
        _checkpoints = checkpoints;
        _feed = feed;
        _startReason = startReason;
        _logger = logger;
        _timeProvider = timeProvider;
        _stateMachine.OnEventAsync += HandleEventAsync;
        _alerts.EmailCreated += UpdateCheckpoint;
    }

    /// <summary>
    /// Checks the pair at regular intervals, no matter how long a check takes. Once Warden is stopped,
    /// the services are brought into a safe state, and the last emails are sent.
    /// </summary>
    /// <param name="ct">Cancelled when Warden is stopped or the pair is removed.</param>
    /// <param name="isRemoved">Returns true if the pair is removed while Warden keeps running.</param>
    public async Task RunAsync(CancellationToken ct, Func<bool>? isRemoved = null)
    {
        _logger.LogInformation("Starting monitoring loop for pair: {PairName}", _stateMachine.Name);
        ContinueAfterRestart();

        PeriodicTimer timer = new(_interval, _timeProvider);
        try
        {
            do
            {
                int operations = _stateMachine.OperationCount;
                await CheckAsync(ct);
                _alerts.SendDueSummary();
                _alerts.UseChangedSettings();
                UpdateCheckpoint();
                _feed.Notify();

                // If Warden has just started or stopped a service, it gets the whole interval to get ready. The old timer
                // could end earlier, or even at once after a long failover.
                if (_stateMachine.OperationCount != operations)
                {
                    timer.Dispose();
                    timer = new PeriodicTimer(_interval, _timeProvider);
                }
            }
            while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Warden is stopping, so there are no further checks.
        }
        finally
        {
            timer.Dispose();
        }

        bool removed = isRemoved?.Invoke() == true;
        await _stateMachine.ShutDownAsync(removed);
        AddEndOfMonitoring(_timeProvider.GetUtcNow(), removed ? RemovedReason : StoppedReason);
        UpdateCheckpoint();
        await _alerts.FlushAsync(EmailTimeout);

        // If the pair is added again, its new runner uses the same alerts. They must no longer change the state of this one.
        _alerts.EmailCreated -= UpdateCheckpoint;
        _stateMachine.OnEventAsync -= HandleEventAsync;
    }

    /// <summary>
    /// Sends the emails that could not be sent before the restart, and closes the gap in the history. This also applies to a pair
    /// that has been removed and added again. The gap is Startup in the history, so the dashboard does not show a state for it.
    /// </summary>
    private void ContinueAfterRestart()
    {
        string name = _stateMachine.Name;
        PairSnapshot current = _stateMachine.Snapshot;
        DateTimeOffset now = _timeProvider.GetUtcNow();
        _alerts.Resend(_checkpoints.GetLastUnsentEmails(name));

        if (_history.GetNewest(name, 1) is [HistoryEntry last])
        {
            // Without this entry, Warden did not record its stop, for example because it crashed. The gap begins when it last certainly checked the pair.
            if (last.To != PairState.Startup)
                AddEndOfMonitoring(GetCrashTime(last, now), CrashReason);

            if (current.State != PairState.Startup)
                _history.Add(new HistoryEntry(name, now, PairState.Startup, current.State, _startReason));
        }

        if (current.State != PairState.Startup)
            _logger.LogInformation("Pair '{PairName}' is still in the state {State} after the restart (since {Since:u}).", name, current.State.ToString(), current.StateChangedAt);

        UpdateCheckpoint();
    }

    /// <summary>
    /// Returns until when Warden certainly checked the pair: when it last saved its state, but not before the last change. If Warden did not
    /// monitor the pair before the restart, for example after an update from a version without this entry, it is the last change.
    /// If the clock was set back, it is not in the future.
    /// </summary>
    private DateTimeOffset GetCrashTime(HistoryEntry last, DateTimeOffset now)
    {
        DateTimeOffset crashTime = _checkpoints.GetLastSavedAt(_stateMachine.Name) is { } savedAt && savedAt > last.Time ? savedAt : last.Time;
        return crashTime < now ? crashTime : now;
    }

    /// <summary>
    /// From now on, nobody checks the pair. Like the time before the first check, the history shows this as Startup.
    /// </summary>
    private void AddEndOfMonitoring(DateTimeOffset time, string reason)
    {
        HistoryEntry? last = _history.GetNewest(_stateMachine.Name, 1) is [HistoryEntry entry] ? entry : null;
        PairState state = last?.To ?? _stateMachine.Snapshot.State;
        if (state != PairState.Startup)
            _history.Add(new HistoryEntry(_stateMachine.Name, time, state, PairState.Startup, reason));
    }

    /// <summary>
    /// Is called after each check and when there is a new email, but never at another time during a check. The state changes at the
    /// beginning of a failover, but its alert only follows at the end. If Warden crashed in between, the new state would hide
    /// that the admin does not know about the outage yet.
    /// </summary>
    private void UpdateCheckpoint() => _checkpoints.Update(_stateMachine.Name, _stateMachine.Checkpoint);

    /// <summary>
    /// Checks the pair once. An unexpected error is logged, so it does not end the monitoring.
    /// </summary>
    private async Task CheckAsync(CancellationToken ct)
    {
        try
        {
            await _stateMachine.SetMaintenanceAsync(await _maintenanceMode.IsActiveAsync(_stateMachine.Name, ct));
            await _stateMachine.TickAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Warden is stopping, so this is not an error.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred while processing pair: {PairName}", _stateMachine.Name);
        }
    }

    /// <summary>
    /// Writes the event to the log and the history, or informs the admin. This switch and the next one need no default,
    /// so the compiler warns if a new kind of event is missing.
    /// </summary>
    private Task HandleEventAsync(PairEvent pairEvent)
    {
        return pairEvent switch
        {
            StateChanged change => Run(() =>
            {
                _logger.LogInformation("Pair '{PairName}': {Message}", _stateMachine.Name, change.Message);
                _history.Add(new HistoryEntry(_stateMachine.Name, change.Time, change.From, change.To, change.Reason));
                _feed.Notify(); // During a switch, the dashboard shows the new state at once, not only after the check.
            }),
            FailoverRepeated => Run(() => _logger.LogInformation("Pair '{PairName}': {Message}", _stateMachine.Name, pairEvent.Message)),
            OperationFailed => Run(() => _logger.LogWarning("Operation failed in pair '{PairName}': {Message}", _stateMachine.Name, pairEvent.Message)),
            PairAlert alert => _alerts.SendAsync(GetSubject(alert), alert.Message)
        };

        static Task Run(Action action)
        {
            action();
            return Task.CompletedTask;
        }
    }

    private static string GetSubject(PairAlert alert) => alert switch
    {
        MainServiceCrashed => "MAIN SERVICE CRASHED",
        MainServiceRecovered => "SERVICE RECOVERED",
        RecoveryFailed => "RECOVERY FAILED",
        FallbackFailed => "FALLBACK FAILED",
        FallbackRecovered => "FALLBACK RECOVERED",
        FallbackStopped => "FALLBACK STOPPED",
        FallbackNotStopped => "FALLBACK NOT STOPPED",
        MaintenanceChanged => "MAINTENANCE"
    };
}
