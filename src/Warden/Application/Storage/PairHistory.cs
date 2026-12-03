namespace Warden.Application.Storage;

/// <summary>
/// The last changes of the state of all pairs. Adding an entry never waits for the disk, because <see cref="StorageWriter"/>
/// saves the entries later. Several threads may use this class at the same time, except for loading and saving.
/// </summary>
public sealed class PairHistory(IHistoryStore store)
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
    private bool _hasTooManyStoredEntries;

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
    /// once they make up most of it. Otherwise, all entries would have to be written every time. If removing them fails,
    /// it is repeated the next time, but new entries are still saved.
    /// </summary>
    public async Task SaveAsync()
    {
        long lastNumber;
        HistoryEntry[] allEntries;
        HistoryEntry[] newEntries;
        lock (_lock)
        {
            if (_lastNumber == _lastSavedNumber && !_hasTooManyStoredEntries)
                return;

            lastNumber = _lastNumber;
            (long Number, HistoryEntry Entry)[] ordered = [.. _entries.Values.SelectMany(entries => entries).OrderBy(numbered => numbered.Number)];
            allEntries = [.. ordered.Select(numbered => numbered.Entry)];
            newEntries = [.. ordered.Where(numbered => numbered.Number > _lastSavedNumber).Select(numbered => numbered.Entry)];
        }

        if (newEntries.Length > 0)
        {
            await store.AppendAsync(newEntries);
            _storedCount += newEntries.Length;
            _lastSavedNumber = lastNumber;
        }

        _hasTooManyStoredEntries = _storedCount > 2 * allEntries.Length + MaxEntries;
        if (!_hasTooManyStoredEntries)
            return;

        await store.ReplaceAsync(allEntries);
        _storedCount = allEntries.Length;
        _hasTooManyStoredEntries = false;
    }
}
