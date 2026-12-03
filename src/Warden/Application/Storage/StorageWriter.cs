namespace Warden.Application.Storage;

/// <summary>
/// Loads the history and the checkpoints when Warden starts, and saves their changes in the background. The monitoring never
/// waits for the disk, so a slow or full disk cannot delay a failover. Errors are only logged.
/// </summary>
public class StorageWriter(PairHistory history, Checkpoints checkpoints, ILogger<StorageWriter> logger, TimeProvider timeProvider) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    private string? _lastProblem;

    /// <inheritdoc/>
    /// <remarks>The host waits for this before it starts the worker, so the last state of all pairs is already known.</remarks>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (await TryAsync(() => checkpoints.LoadAsync(cancellationToken)) is { } checkpointError)
            logger.LogError(checkpointError, "The last state cannot be read ({Error}). Warden begins from the start, so it may repeat some alerts.", checkpointError.Message);

        if (await TryAsync(() => history.LoadAsync(cancellationToken)) is { } historyError)
            logger.LogError(historyError, "The history cannot be read ({Error}). New changes are still saved.", historyError.Message);

        await base.StartAsync(cancellationToken);
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(Interval, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                await SaveAsync();
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Warden is stopping. The host has already ended the worker, so there are no further changes.
        }

        await SaveAsync();
    }

    /// <summary>
    /// Saves all changes. A problem with one of the files does not affect the other one.
    /// </summary>
    private async Task SaveAsync()
    {
        Exception? checkpointError = await TryAsync(checkpoints.SaveAsync);
        Exception? historyError = await TryAsync(history.SaveAsync);
        LogNewResult(checkpointError ?? historyError);
    }

    private static async Task<Exception?> TryAsync(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    /// <summary>
    /// Logs the result if it is different from the last one. Otherwise, a full disk would lead to a new entry every second.
    /// </summary>
    private void LogNewResult(Exception? error)
    {
        if (error?.Message == _lastProblem)
            return;

        _lastProblem = error?.Message;

        if (error is null)
            logger.LogInformation("The history and the current state can be saved again.");
        else
            logger.LogError(error, "The history or the current state cannot be saved ({Error}). Warden keeps trying and still monitors all pairs. "
                + "Until this works again, it may repeat some alerts after a restart.", error.Message);
    }
}
