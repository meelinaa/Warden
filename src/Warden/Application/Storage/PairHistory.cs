namespace Warden.Application.Storage;

/// <summary>
/// The last changes of the state of all pairs. Adding an entry never waits for the disk, because <see cref="StorageWriter"/>
/// saves the entries later. Several threads may use this class at the same time, except for loading and saving.
/// </summary>
public sealed class PairHistory(IHistoryStore store, ILogger<PairHistory> logger)
{
    /// <summary>
    /// How many entries are kept for each pair.
    /// </summary>
    public const int MaxEntries = 1000;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Queue<(long Number, HistoryEntry Entry)>> _entries = [with(StringComparer.OrdinalIgnoreCase)];
    private long _lastNumber;
    private long _lastSavedNumber;
    private int _storedCount; // Also includes old entries that are no longer needed

    /// <summary>
    /// Loads the entries that were saved before the last restart. Has to be called before all other methods.
    /// </summary>
    public async Task LoadAsync(CancellationToken ct)
    {
        IReadOnlyList<HistoryEntry> entries = await store.LoadAsync(ct);
        foreach (HistoryEntry entry in entries)
            Add(entry);

        _lastSavedNumber = _lastNumber;
        _storedCount = entries.Count;
    }

    public void Add(HistoryEntry entry)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(entry.Pair, out Queue<(long Number, HistoryEntry Entry)>? entries))
                _entries[entry.Pair] = entries = new();

            entries.Enqueue((++_lastNumber, entry));
            if (entries.Count > MaxEntries)
                entries.Dequeue();
        }
    }

    /// <summary>
    /// Returns the last changes of a pair, beginning with the newest one.
    /// </summary>
    public IReadOnlyList<HistoryEntry> GetNewest(string pairName, int count = MaxEntries)
    {
        lock (_lock)
        {
            return _entries.TryGetValue(pairName, out Queue<(long Number, HistoryEntry Entry)>? entries)
                ? [.. entries.Select(numbered => numbered.Entry).Reverse().Take(count)]
                : [];
        }
    }

    /// <summary>
    /// Saves all new entries. If this fails, they are saved the next time. Old entries are only removed from the store
    /// once they make up most of it. Otherwise, all entries would have to be written every time.
    /// </summary>
    public async Task SaveAsync()
    {
        long lastNumber;
        HistoryEntry[] allEntries;
        HistoryEntry[] newEntries;
        lock (_lock)
        {
            if (_lastNumber == _lastSavedNumber)
                return;

            lastNumber = _lastNumber;
            (long Number, HistoryEntry Entry)[] ordered = [.. _entries.Values.SelectMany(entries => entries).OrderBy(numbered => numbered.Number)];
            allEntries = [.. ordered.Select(numbered => numbered.Entry)];
            newEntries = [.. ordered.Where(numbered => numbered.Number > _lastSavedNumber).Select(numbered => numbered.Entry)];
        }

        await store.AppendAsync(newEntries);
        _storedCount += newEntries.Length;
        _lastSavedNumber = lastNumber;

        if (_storedCount > 2 * allEntries.Length + MaxEntries)
            await RemoveOldEntriesAsync(allEntries);
    }

    /// <summary>
    /// Only keeps the entries that are still needed. If this fails, for example because another program is using the file,
    /// nothing is lost. It is repeated when there are new entries.
    /// </summary>
    private async Task RemoveOldEntriesAsync(HistoryEntry[] neededEntries)
    {
        try
        {
            await store.ReplaceAsync(neededEntries);
            _storedCount = neededEntries.Length;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Old entries cannot be removed from the history ({Error}). New ones are still saved. Warden tries again after the next change.", ex.Message);
        }
    }
}
