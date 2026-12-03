using Warden.Application.Notifications;
using Warden.Domain.StateMachine;

namespace Warden.Application.Monitoring;

/// <summary>
/// Monitors a single pair until Warden is stopped. The events of the pair are logged, and the admin is informed about its alerts.
/// </summary>
public class PairRunner
{
    /// <summary>
    /// How long Warden waits for its emails when it is stopped. This is part of the ShutdownTimeout in Program.cs.
    /// </summary>
    private static readonly TimeSpan EmailTimeout = TimeSpan.FromSeconds(30);

    private readonly PairStateMachine _stateMachine;
    private readonly PairAlerts _alerts;
    private readonly TimeSpan _interval;
    private readonly IMaintenanceMode _maintenanceMode;
    private readonly ILogger<PairRunner> _logger;
    private readonly TimeProvider _timeProvider;

    /// <param name="interval">How often the pair is checked.</param>
    public PairRunner(PairStateMachine stateMachine, PairAlerts alerts, TimeSpan interval, IMaintenanceMode maintenanceMode,
        ILogger<PairRunner> logger, TimeProvider timeProvider)
    {
        // Zero would check without any pause, a negative value would end the loop after the first check.
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);

        _stateMachine = stateMachine;
        _alerts = alerts;
        _interval = interval;
        _maintenanceMode = maintenanceMode;
        _logger = logger;
        _timeProvider = timeProvider;
        _stateMachine.OnEventAsync += HandleEventAsync;
    }

    /// <summary>
    /// Checks the pair again and again. Once Warden is stopped, the services are brought into a safe state, and the last emails are sent.
    /// </summary>
    /// <param name="ct">Cancelled when Warden is stopped.</param>
    public async Task RunAsync(CancellationToken ct)
    {
        _logger.LogInformation("Starting monitoring loop for pair: {PairName}", _stateMachine.Name);
        while (!ct.IsCancellationRequested)
        {
            await CheckAsync(ct);
            _alerts.SendDueSummary();
            await Task.Delay(_interval, _timeProvider, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await _stateMachine.ShutDownAsync();
        await _alerts.FlushAsync(EmailTimeout);
    }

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
    /// Writes the event to the log or informs the admin. This switch and the next one need no default,
    /// so the compiler warns if a new kind of event is missing.
    /// </summary>
    private Task HandleEventAsync(PairEvent pairEvent)
    {
        return pairEvent switch
        {
            StateChanged => Run(() => _logger.LogInformation("Pair '{PairName}': {Message}", _stateMachine.Name, pairEvent.Message)),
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
