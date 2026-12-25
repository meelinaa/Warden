namespace Warden.Domain.StateMachine;

/// <summary>
/// Performs the steps of a failover to the fallback and of the return to the main service.
/// <see cref="PairStateMachine"/> decides when this happens. Notifications come last, so they cannot delay a switch.
/// </summary>
internal sealed class ServiceSwitcher(string pairName, MainServiceController main, FallbackController fallback, PairReporter reporter)
{
    /// <summary>
    /// True after a restart of Warden during an outage, until the next switch to the fallback.
    /// </summary>
    public bool MustRepeatFailover { get; set; }

    /// <summary>
    /// Stops the main service and starts the fallback, because a new outage has begun.
    /// </summary>
    public async Task FailOverAsync()
    {
        Exception? fallbackError = await SwitchToFallbackAsync(isNewOutage: true);
        main.IsStartedByWarden = false; // Even if it could not be stopped. Who started it only matters within an outage.
        main.IsRecoveryFailureReported = false;

        await reporter.NotifyAsync(new MainServiceCrashed(
            $"The main service for {pairName} failed. {fallback.DescribeStart(fallbackError)} {main.DescribeWayBack()}"));

        if (fallbackError is not null)
            await fallback.ReportStartFailureAsync(fallbackError);
    }

    /// <summary>
    /// Repeats the failover of an earlier outage after a restart of Warden. The services may have changed in the meantime.
    /// If the server has been restarted as well, it may have started both of them, and possibly none of them works,
    /// for example because the broken main service uses the port of the fallback. There is no second alert for the same outage.
    /// </summary>
    public async Task RepeatFailoverAsync()
    {
        Exception? fallbackError = await SwitchToFallbackAsync(isNewOutage: false);
        await reporter.NotifyAsync(new FailoverRepeated(
            $"After the restart, the main service failed {main.DescribeFailedChecks()}. Warden has repeated the failover."));

        if (fallbackError is not null)
            await fallback.ReportStartFailureAsync(fallbackError);
    }

    /// <summary>
    /// Stops the main service, because it failed again during the recovery, and makes sure that the fallback is running.
    /// </summary>
    public async Task AbortRecoveryAsync()
    {
        bool wasStartedByWarden = main.IsStartedByWarden;
        Exception? fallbackError;

        if (MustRepeatFailover)
        {
            fallbackError = await SwitchToFallbackAsync(isNewOutage: false);
        }
        else
        {
            await main.StopAsync();
            fallbackError = await fallback.EnsureStartedAsync();
            main.RegisterFailure();
        }

        await main.ReportRecoveryFailureAsync(wasStartedByWarden);

        if (fallbackError is not null)
            await fallback.ReportStartFailureAsync(fallbackError);
    }

    /// <summary>
    /// Stops the fallback, because the main service is stable again. Services that depend on the main service
    /// are started again. If this fails, the recovery was still successful, but the admin has to know.
    /// </summary>
    public async Task CompleteRecoveryAsync()
    {
        main.RegisterRecovery();

        Exception? stopError = await fallback.TryStopAsync();
        Exception? dependentsError = await main.StartDependentsAsync();

        string problem = dependentsError is null ? "" : $" {dependentsError.Message}";
        await reporter.NotifyAsync(new MainServiceRecovered($"The main service for {pairName} has recovered.{problem}"));

        if (stopError is not null)
            await fallback.ReportStopFailureAsync(stopError);
    }

    /// <summary>
    /// Stops the main service and starts the fallback. An unhealthy fallback gets a fresh start.
    /// </summary>
    /// <returns>An error for <see cref="FallbackController.ReportStartFailureAsync"/>, or null if the fallback was started.</returns>
    private async Task<Exception?> SwitchToFallbackAsync(bool isNewOutage)
    {
        MustRepeatFailover = false;
        await main.StopAsync();
        Exception? fallbackError = await fallback.StartForFailoverAsync(fallback.Health, isNewOutage);

        main.RegisterFailure();
        return fallbackError;
    }
}
