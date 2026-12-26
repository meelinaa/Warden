namespace Warden.Application.Monitoring;

/// <summary>
/// Starts the monitoring of all pairs together with Warden, and ends it when Warden is stopped.
/// <see cref="PairSupervisor"/> monitors each pair, also the ones that are added while Warden is running.
/// </summary>
public class Worker(PairCatalog catalog, PairSupervisor supervisor, PairRunnerFactory runnerFactory, ILogger<Worker> logger) : BackgroundService
{
    /// <summary>
    /// Monitors all pairs at the same time until Warden is stopped.
    /// </summary>
    /// <param name="stoppingToken">Cancelled when Warden is stopped.</param>
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("---------------------------------------------");
        logger.LogInformation("Worker service is starting.");
        logger.LogInformation("---------------------------------------------\n");

        if (catalog.Pairs.Count == 0)
            logger.LogWarning("No pairs are configured, so nothing is monitored. Add them in the dashboard.");

        runnerFactory.SendEmailsOfRemovedPairs(catalog.Pairs.Select(pair => pair.Name));
        return supervisor.RunAsync(() => catalog.Pairs, stoppingToken);
    }
}
