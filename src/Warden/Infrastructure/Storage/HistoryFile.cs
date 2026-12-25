using System.Text.Json;
using Warden.Application.Storage;

namespace Warden.Infrastructure.Storage;

/// <summary>
/// Saves the history in the format JSON Lines. Every line contains one entry, so new entries only have to be added at the end,
/// and a damaged line does not affect the others.
/// </summary>
public sealed class HistoryFile(string path, ILogger<HistoryFile> logger) : IHistoryStore
{
    /// <inheritdoc/>
    public async Task<IReadOnlyList<HistoryEntry>> LoadAsync(CancellationToken ct)
    {
        if (!File.Exists(path))
            return [];

        // JsonSerializer.DeserializeAsyncEnumerable can also read JSON Lines, but the first damaged line would end it.
        string[] lines = await File.ReadAllLinesAsync(path, ct);
        List<HistoryEntry> entries = [with(capacity: lines.Length)];
        int damagedLines = 0;

        foreach (string line in lines.Where(line => line != ""))
        {
            if (Parse(line) is { } entry)
                entries.Add(entry);
            else
                damagedLines++;
        }

        if (damagedLines > 0)
            logger.LogWarning("{Path} contains damaged lines. They are left out: {Count}", path, damagedLines);

        return entries;
    }

    /// <inheritdoc/>
    public async Task AppendAsync(IEnumerable<HistoryEntry> entries)
    {
        StorageFile.CreateFolderOf(path);
        // Without a buffer, nothing can be written after an error when the file is closed.
        await using FileStream stream = new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, bufferSize: 0);
        long oldLength = stream.Length;

        try
        {
            EndLastLine(stream);
            await WriteAsync(stream, entries);
        }
        catch
        {
            stream.SetLength(oldLength); // Otherwise, the next attempt would save some entries twice.
            throw;
        }
    }

    /// <inheritdoc/>
    public Task ReplaceAsync(IEnumerable<HistoryEntry> entries) => StorageFile.ReplaceAsync(path, stream => WriteAsync(stream, entries));

    /// <summary>
    /// Writes every entry in its own line.
    /// </summary>
    private static Task WriteAsync(Stream stream, IEnumerable<HistoryEntry> entries)
        => JsonSerializer.SerializeAsyncEnumerable(stream, entries.ToAsyncEnumerable(), topLevelValues: true, StorageFile.JsonOptions);

    /// <summary>
    /// After a crash, the last line can be incomplete. Without a line break, the first new entry would be damaged as well.
    /// </summary>
    private static void EndLastLine(FileStream stream)
    {
        if (stream.Length == 0)
            return;

        stream.Seek(-1, SeekOrigin.End);
        if (stream.ReadByte() != '\n')
            stream.WriteByte((byte)'\n');
    }

    private static HistoryEntry? Parse(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<HistoryEntry>(line, StorageFile.JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
