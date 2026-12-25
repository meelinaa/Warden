namespace Warden.Application.Configuration;

/// <summary>
/// Saves the pairs that Warden monitors. They can be added and removed in the dashboard, so they are not in appsettings.json.
/// </summary>
public interface IPairStore
{
    /// <summary>
    /// Where the pairs are saved, for messages in the log.
    /// </summary>
    string Location { get; }

    /// <summary>
    /// Returns the saved pairs, or null if nothing has been saved yet.
    /// </summary>
    /// <exception cref="Exception">The saved pairs cannot be read, for example because the file was changed by hand and is damaged.</exception>
    Task<IReadOnlyList<MonitorPairConfig>?> LoadAsync(CancellationToken ct);

    /// <summary>
    /// Replaces all saved pairs. If this fails, the old ones are kept. It cannot be cancelled, so a change in the dashboard is also
    /// completed if the page is closed in the meantime.
    /// </summary>
    Task SaveAsync(IReadOnlyList<MonitorPairConfig> pairs);
}
