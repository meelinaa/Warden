namespace Warden.Application.Storage;

/// <summary>
/// Saves the history permanently. Every method throws if this is not possible. Only loading can be cancelled,
/// because the last changes are saved while Warden is being stopped.
/// </summary>
public interface IHistoryStore
{
    /// <summary>
    /// Returns all entries in the order in which they were saved. Entries that cannot be read are left out.
    /// </summary>
    Task<IReadOnlyList<HistoryEntry>> LoadAsync(CancellationToken ct);

    /// <summary>
    /// Adds entries at the end. If this fails, none of them is saved.
    /// </summary>
    Task AppendAsync(IEnumerable<HistoryEntry> entries);

    /// <summary>
    /// Replaces all entries. If this fails, the old ones are kept.
    /// </summary>
    Task ReplaceAsync(IEnumerable<HistoryEntry> entries);
}
