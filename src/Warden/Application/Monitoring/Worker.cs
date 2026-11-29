using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Core;
using Warden.Application.Configuration;
using Warden.Application.Notifications;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;

namespace Warden.Application.Monitoring;

/// <summary>
/// Background worker service that initializes and manages the monitoring loops for all configured monitor pairs.
/// This service is essential for keeping the state machines ticking and the application running continually.
/// </summary>
public class Worker(ILogger<Worker> logger, IOptions<MonitorSettings> options, IMonitorTargetFactory targetFactory, PairManager pairManager, IEmailNotifier emailNotifier) : BackgroundService
{
    private readonly ILogger<Worker> _logger = logger;
    private readonly IEmailNotifier _emailNotifier = emailNotifier;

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
        PairStateMachine stateMachine = CreatePair(pair, mainTarget, fallbackTarget);
        
        pairManager.Register(pair.Name, stateMachine);
        _logger.LogInformation("Starting monitoring loop for pair: {PairName}", pair.Name);
        // Initialize the startup state for the pair
        await stateMachine.FireAsync(PairTrigger.Initialized);
        while (!ct.IsCancellationRequested)
        {
            try
            {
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

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(pair.HealthCheckIntervalSeconds), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public PairStateMachine CreatePair(MonitorPairConfig pair, IMonitorTarget main, IMonitorTarget fallback)
    {
        var stateMachine = new PairStateMachine(pair.Name, main, fallback, pair.ToPolicy());

        stateMachine.OnMainServiceCrashedAsync += (sender, message) => SendAlertInBackground(sender.Name, "MAIN SERVICE CRASHED", message);
        stateMachine.OnMainServiceRecoveredAsync += (sender, message) => SendAlertInBackground(sender.Name, "SERVICE RECOVERED", message);
        stateMachine.OnRecoveryFailedAsync += (sender, message) => SendAlertInBackground(sender.Name, "RECOVERY FAILED", message);
        stateMachine.OnFallbackFailedAsync += (sender, message) => SendAlertInBackground(sender.Name, "FALLBACK FAILED", message);
        stateMachine.OnFallbackRecoveredAsync += (sender, message) => SendAlertInBackground(sender.Name, "FALLBACK RECOVERED", message);
        stateMachine.OnFallbackStoppedAsync += (sender, message) => SendAlertInBackground(sender.Name, "FALLBACK STOPPED", message);
        stateMachine.OnFallbackStopFailedAsync += (sender, message) => SendAlertInBackground(sender.Name, "FALLBACK NOT STOPPED", message);

        stateMachine.OnOperationFailedAsync += (sender, message) =>
        {
            _logger.LogWarning("Operation failed in pair '{PairName}': {Message}", sender.Name, message);
            return Task.CompletedTask;
        };

        return stateMachine;
    }

    /// <summary>
    /// Sends an alert in the background (fire and forget), so SMTP retries never delay the health checks.
    /// </summary>
    private Task SendAlertInBackground(string pairName, string subject, string message)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await _emailNotifier.SendAlertAsync(pairName, subject, message);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Background email send failed for pair '{PairName}'", pairName);
            }
        });
        return Task.CompletedTask;
    }
}
