using Microsoft.Extensions.Options;
using Warden.Application.Configuration;
using Warden.Application.Notifications;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;

namespace Warden.Application.Monitoring;

/// <summary>
/// Background worker service that initializes and manages the monitoring loops for all configured monitor pairs.
/// This service is essential for keeping the state machines ticking and the application running continually.
/// </summary>
public class Worker(ILogger<Worker> logger, IOptions<MonitorSettings> options, IMonitorTargetFactory targetFactory, PairManager pairManager, IEmailNotifier emailNotifier,
    IMaintenanceMode maintenanceMode, TimeProvider? timeProvider = null) : BackgroundService
{
    /// <summary>
    /// How long Warden waits for its emails when it is stopped. This is part of the ShutdownTimeout in Program.cs.
    /// </summary>
    private static readonly TimeSpan EmailTimeout = TimeSpan.FromSeconds(30);

    private readonly ILogger<Worker> _logger = logger;
    private readonly IEmailNotifier _emailNotifier = emailNotifier;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// Executes the background service logic, reading monitor pairs from the configuration and starting their loops.
    /// </summary>
    /// <param name="stoppingToken">Token to monitor for cancellation requests.</param>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("---------------------------------------------");
        _logger.LogInformation("Worker service is starting.");
        _logger.LogInformation("---------------------------------------------\n");
        List<MonitorPairConfig> pairs = options.Value.MonitorPairs;
        if (pairs.Count == 0)
            _logger.LogWarning("No pairs are configured, so nothing is monitored. Check MonitorPairs in the configuration.");

        IEnumerable<Task> tasks = pairs.Select(pair => MonitorPairAsync(pair, stoppingToken));
        await Task.WhenAll(tasks);
    }

    /// <summary>
    /// Monitors a single pair and reports immediately if its monitoring ends with an error.
    /// Task.WhenAll alone would only report the error after all other pairs have ended as well.
    /// </summary>
    /// <param name="pair">The monitor pair configuration.</param>
    /// <param name="ct">Cancellation token to stop the monitoring.</param>
    private async Task MonitorPairAsync(MonitorPairConfig pair, CancellationToken ct)
    {
        try
        {
            await RunPairLoop(pair, ct);
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Pair '{PairName}' is not monitored. Check its configuration.", pair.Name);
            throw; // If no pair can be monitored, the worker fails and the host stops.
        }
    }

    /// <summary>
    /// Runs the monitoring loop for a single monitor pair, ticking its state machine at the configured interval.
    /// </summary>
    /// <param name="pair">The monitor pair configuration.</param>
    /// <param name="ct">Cancellation token to stop the loop.</param>
    private async Task RunPairLoop(MonitorPairConfig pair, CancellationToken ct)
    {
        // Zero would check without any pause, a negative value would end the loop after the first check.
        ArgumentOutOfRangeException.ThrowIfLessThan(pair.HealthCheckIntervalSeconds, 1);

        IMonitorTarget mainTarget = targetFactory.Create(pair.Main);
        IMonitorTarget fallbackTarget = targetFactory.Create(pair.Fallback);
        PairAlerts alerts = CreateAlerts(pair.Name);
        PairStateMachine stateMachine = CreatePair(pair, mainTarget, fallbackTarget, alerts);

        pairManager.Register(pair.Name, stateMachine);
        _logger.LogInformation("Starting monitoring loop for pair: {PairName}", pair.Name);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await stateMachine.SetMaintenanceAsync(await maintenanceMode.IsActiveAsync(pair.Name, ct));
                await stateMachine.TickAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error occurred while processing pair: {PairName}", pair.Name);
            }

            alerts.SendDueSummary();

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(pair.HealthCheckIntervalSeconds), _timeProvider, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        await stateMachine.ShutDownAsync();
        await alerts.FlushAsync(EmailTimeout);
    }

    public PairAlerts CreateAlerts(string pairName)
        => new(pairName, TimeSpan.FromMinutes(options.Value.AlertCooldownMinutes), _emailNotifier, _logger, _timeProvider);

    public PairStateMachine CreatePair(MonitorPairConfig pair, IMonitorTarget main, IMonitorTarget fallback, PairAlerts alerts)
    {
        var stateMachine = new PairStateMachine(pair.Name, main, fallback, pair.ToPolicy(), _timeProvider);

        stateMachine.OnEventAsync += pairEvent => HandleEventAsync(pair.Name, pairEvent, alerts);
        return stateMachine;
    }

    /// <summary>
    /// Writes the event to the log or informs the admin. This switch and the next one need no default,
    /// so the compiler warns if a new kind of event is missing.
    /// </summary>
    private Task HandleEventAsync(string pairName, PairEvent pairEvent, PairAlerts alerts)
    {
        return pairEvent switch
        {
            StateChanged => Run(() => _logger.LogInformation("Pair '{PairName}': {Message}", pairName, pairEvent.Message)),
            OperationFailed => Run(() => _logger.LogWarning("Operation failed in pair '{PairName}': {Message}", pairName, pairEvent.Message)),
            PairAlert alert => alerts.SendAsync(GetSubject(alert), alert.Message)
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
