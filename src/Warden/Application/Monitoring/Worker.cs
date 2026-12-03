using Microsoft.Extensions.Options;
using Warden.Application.Configuration;

namespace Warden.Application.Monitoring;

/// <summary>
/// Starts the monitoring of all configured pairs together with Warden, and ends it when Warden is stopped.
/// A <see cref="PairRunner"/> monitors each of them.
/// </summary>
public class Worker(IOptions<MonitorSettings> options, PairRunnerFactory runnerFactory, ILogger<Worker> logger) : BackgroundService
{
    /// <summary>
    /// Monitors all pairs at the same time.
    /// </summary>
    /// <param name="stoppingToken">Cancelled when Warden is stopped.</param>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("---------------------------------------------");
        logger.LogInformation("Worker service is starting.");
        logger.LogInformation("---------------------------------------------\n");
        List<MonitorPairConfig> pairs = options.Value.MonitorPairs;
        if (pairs.Count == 0)
            logger.LogWarning("No pairs are configured, so nothing is monitored. Check MonitorPairs in the configuration.");

        runnerFactory.SendEmailsOfRemovedPairs();

        // Some operations block their thread, for example starting a Windows service. Because of Task.Run, this does not delay the other pairs.
        await Task.WhenAll(pairs.Select(pair => Task.Run(() => MonitorPairAsync(pair, stoppingToken))));
    }

    /// <summary>
    /// Monitors a single pair and reports immediately if its monitoring ends with an error.
    /// Task.WhenAll alone would only report the error after all other pairs have ended as well.
    /// </summary>
    private async Task MonitorPairAsync(MonitorPairConfig pair, CancellationToken ct)
    {
        try
        {
            PairRunner runner = runnerFactory.Create(pair);
            await runner.RunAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "Pair '{PairName}' is not monitored. Check its configuration.", pair.Name);
            throw; // If no pair can be monitored, the worker fails and the host stops.
        }
    }
}
