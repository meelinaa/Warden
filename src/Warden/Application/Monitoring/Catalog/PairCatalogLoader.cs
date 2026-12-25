namespace Warden.Application.Monitoring;

/// <summary>
/// Loads the pairs when Warden starts, after the history and the checkpoints and before the worker. If they cannot be read
/// or contain mistakes, Warden does not start, and the log says why. The API and the dashboard need them as well.
/// </summary>
public sealed class PairCatalogLoader(PairCatalog catalog) : IHostedService
{
    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken) => catalog.LoadAsync(cancellationToken);

    /// <inheritdoc/>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
