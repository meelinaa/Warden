using System.Text.Json;
using Warden.Application.Storage;

namespace Warden.Infrastructure.Storage;

/// <summary>
/// Saves the current state of Warden as a JSON file.
/// </summary>
public sealed class CheckpointFile(string path, ILogger<CheckpointFile> logger) : ICheckpointStore
{
    /// <inheritdoc/>
    /// <remarks>A damaged file is renamed. It may contain unsent emails, and it would be replaced soon.</remarks>
    public async Task<SavedState?> LoadAsync(CancellationToken ct)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            await using FileStream stream = File.OpenRead(path);
            SavedState? state = await JsonSerializer.DeserializeAsync<SavedState>(stream, StorageFile.JsonOptions, ct);
            return IsComplete(state) ? state : throw new JsonException("A value is missing.");
        }
        catch (JsonException ex)
        {
            string newPath = Path.ChangeExtension(path, ".damaged.json");
            File.Move(path, newPath, overwrite: true);
            logger.LogError(ex, "{Path} is damaged ({Error}). Warden begins from the start, so it may repeat some alerts. "
                + "The file may contain emails that have not been sent yet. It is now called {NewPath}.", path, ex.Message, newPath);
            return null;
        }
    }

    /// <inheritdoc/>
    public Task SaveAsync(SavedState state)
        => StorageFile.ReplaceAsync(path, stream => JsonSerializer.SerializeAsync(stream, state, StorageFile.JsonOptions));

    /// <inheritdoc/>
    public Task DeleteAsync()
    {
        if (File.Exists(path)) // Otherwise, there would be an error if the folder does not exist.
            File.Delete(path);

        return Task.CompletedTask;
    }

    /// <summary>
    /// JsonSerializer only checks the properties, but not the elements of lists and dictionaries.
    /// </summary>
    private static bool IsComplete(SavedState? state)
        => state?.Pairs.Values.All(pair => pair is not null && pair.UnsentEmails.All(email => email is not null)) == true;
}
