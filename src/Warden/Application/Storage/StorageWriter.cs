namespace Warden.Application.Storage;

/// <summary>
/// Loads the history and the checkpoints when Warden starts, and saves their changes in the background. The monitoring never
/// waits for the disk, so a slow or full disk cannot delay a failover. Errors are only logged.
/// </summary>
public class StorageWriter(PairHistory history, Checkpoints checkpoints, ILogger<StorageWriter> logger, TimeProvider timeProvider) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How often loading and the last save are tried. Another program can block a file for a moment, for example a virus scanner.
    /// </summary>
    private const int MaxAttempts = 5;

    private string? _lastProblem;

    /// <inheritdoc/>
    /// <remarks>The host waits for this before it starts the worker, so the last state of all pairs is already known.</remarks>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (await TryRepeatedlyAsync(() => TryAsync(() => checkpoints.LoadAsync(cancellationToken), cancellationToken), cancellationToken) is { } checkpointError)
            logger.LogError(checkpointError, "The last state cannot be read ({Error}). Warden begins from the start, so it may repeat some alerts. "
                + "Emails that have not been sent yet are lost.", checkpointError.Message);

        if (await TryRepeatedlyAsync(() => TryAsync(() => history.LoadAsync(cancellationToken), cancellationToken), cancellationToken) is { } historyError)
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

        await TryRepeatedlyAsync(SaveAsync, CancellationToken.None);
    }

    /// <summary>
    /// Saves all changes. A problem with one of the files does not affect the other one.
    /// </summary>
    /// <returns>The error, or null if everything has been saved.</returns>
    private async Task<Exception?> SaveAsync()
    {
        Exception? checkpointError = await TryAsync(checkpoints.SaveAsync, CancellationToken.None);
        Exception? historyError = await TryAsync(history.SaveAsync, CancellationToken.None);
        Exception? error = checkpointError ?? historyError;
        LogNewResult(error);
        return error;
    }

    /// <summary>
    /// Repeats an action until it works, but only a few times. Returns the last error, or null if it has worked.
    /// </summary>
    private async Task<Exception?> TryRepeatedlyAsync(Func<Task<Exception?>> tryAsync, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            Exception? error = await tryAsync();
            if (error is null || attempt == MaxAttempts)
                return error;

            await Task.Delay(Interval, timeProvider, ct);
        }
    }

    /// <summary>
    /// Returns the error instead of throwing it. If <paramref name="ct"/> was cancelled, there is no error, because nobody waits for the result.
    /// </summary>
    private static async Task<Exception?> TryAsync(Func<Task> action, CancellationToken ct)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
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
                + "If it is restarted before this works again, it may repeat some alerts, and emails that have not been sent yet may be lost.", error.Message);
    }
}
