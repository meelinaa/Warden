using Warden.Application.Configuration;

namespace Warden.Tests.TestDoubles;

/// <summary>
/// Keeps the saved pairs in memory.
/// </summary>
public sealed class FakePairStore : IPairStore
{
    /// <summary>
    /// Null if nothing has been saved yet.
    /// </summary>
    public IReadOnlyList<MonitorPairConfig>? Pairs { get; set; }

    /// <summary>
    /// If set, loading fails with this error.
    /// </summary>
    public Exception? LoadError { get; set; }

    /// <summary>
    /// If set, saving fails with this error.
    /// </summary>
    public Exception? SaveError { get; set; }

    public int Saves { get; private set; }

    /// <summary>
    /// Completes a save. By default, saving takes no time.
    /// </summary>
    public Task SaveCompleted { get; set; } = Task.CompletedTask;

    public string Location => "pairs.json";

    public Task<IReadOnlyList<MonitorPairConfig>?> LoadAsync(CancellationToken ct)
        => LoadError is null ? Task.FromResult(Pairs) : Task.FromException<IReadOnlyList<MonitorPairConfig>?>(LoadError);

    public async Task SaveAsync(IReadOnlyList<MonitorPairConfig> pairs)
    {
        await SaveCompleted;
        if (SaveError is not null)
            throw SaveError;

        Pairs = [.. pairs];
        Saves++;
    }
}
