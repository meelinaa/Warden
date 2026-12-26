using Warden.Application.Storage;

namespace Warden.Tests.TestDoubles;

/// <summary>
/// Keeps the history in memory.
/// </summary>
public sealed class FakeHistoryStore : IHistoryStore
{
    public List<HistoryEntry> Entries { get; } = [];

    /// <summary>
    /// If set, every operation fails with this error.
    /// </summary>
    public Exception? Error { get; set; }

    /// <summary>
    /// If set, replacing the entries fails with this error.
    /// </summary>
    public Exception? ReplaceError { get; set; }

    /// <summary>
    /// Is called while entries are being saved.
    /// </summary>
    public Action? OnSave { get; set; }

    public int Appends { get; private set; }
    public int Replacements { get; private set; }

    public Task<IReadOnlyList<HistoryEntry>> LoadAsync(CancellationToken ct)
        => Error is null ? Task.FromResult<IReadOnlyList<HistoryEntry>>([.. Entries]) : Task.FromException<IReadOnlyList<HistoryEntry>>(Error);

    public async Task AppendAsync(IEnumerable<HistoryEntry> entries)
    {
        Appends++;
        await SaveAsync(() => Entries.AddRange(entries));
    }

    public async Task ReplaceAsync(IEnumerable<HistoryEntry> entries)
    {
        Replacements++;
        await SaveAsync(() =>
        {
            if (ReplaceError is not null)
                throw ReplaceError;

            Entries.Clear();
            Entries.AddRange(entries);
        });
    }

    private async Task SaveAsync(Action change)
    {
        await Task.Yield();
        OnSave?.Invoke();
        if (Error is not null)
            throw Error;

        change();
    }
}
