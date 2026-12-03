using System.Text.Json;
using Warden.Application.Storage;

namespace Warden.Infrastructure.Storage;

/// <summary>
/// Saves the current state of Warden as a JSON file.
/// </summary>
public sealed class CheckpointFile(string path) : ICheckpointStore
{
    /// <inheritdoc/>
    public async Task<SavedState?> LoadAsync(CancellationToken ct)
    {
        if (!File.Exists(path))
            return null;

        await using FileStream stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<SavedState>(stream, StorageFile.JsonOptions, ct);
    }

    /// <inheritdoc/>
    public Task SaveAsync(SavedState state)
        => StorageFile.ReplaceAsync(path, stream => JsonSerializer.SerializeAsync(stream, state, StorageFile.JsonOptions));
}
