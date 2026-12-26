using System.Text.Json;
using Warden.Application.Storage;

namespace Warden.Infrastructure.Storage;

/// <summary>
/// Saves the current state of Warden as a JSON file. On Windows, a file cannot be replaced while another program is reading it,
/// for example a virus scanner. Until this is possible again, the new state is in a second file, which always contains the newest state.
/// </summary>
public sealed class CheckpointFile(string path, ILogger<CheckpointFile> logger) : ICheckpointStore
{
    private readonly string _newPath = Path.ChangeExtension(path, ".new.json");

    /// <inheritdoc/>
    /// <remarks>A damaged file is renamed, because it may contain unsent emails and would be replaced soon.</remarks>
    public async Task<SavedState?> LoadAsync(CancellationToken ct)
    {
        string newestPath = File.Exists(_newPath) ? _newPath : path;
        if (!File.Exists(newestPath))
            return null;

        try
        {
            await using FileStream stream = File.OpenRead(newestPath);
            SavedState? state = await JsonSerializer.DeserializeAsync<SavedState>(stream, StorageFile.JsonOptions, ct);
            return IsComplete(state) ? state : throw new JsonException("A value is missing.");
        }
        catch (JsonException ex)
        {
            // The old file can be out of date, so it must not be used instead. It is deleted first. If this fails, the next attempt
            // still finds the damaged file.
            if (newestPath == _newPath)
                File.Delete(path);

            string damagedPath = Path.ChangeExtension(path, ".damaged.json");
            File.Move(newestPath, damagedPath, overwrite: true);
            logger.LogError(ex, "{Path} is damaged ({Error}). Warden begins from the start, so it may repeat some alerts. "
                + "The file may contain emails that have not been sent yet. It is now called {NewPath}.", newestPath, ex.Message, damagedPath);
            return null;
        }
    }

    /// <inheritdoc/>
    public async Task SaveAsync(SavedState state)
    {
        await StorageFile.ReplaceAsync(_newPath, stream => JsonSerializer.SerializeAsync(stream, state, StorageFile.JsonOptions));

        try
        {
            File.Move(_newPath, path, overwrite: true);
        }
        catch (Exception)
        {
            // Another program is using one of the files. The state has already been saved, so the new file is used until the next attempt works.
        }
    }

    /// <inheritdoc/>
    public Task DeleteAsync()
    {
        // In this order. If the old file cannot be deleted, the new one is still needed.
        foreach (string file in new[] { path, _newPath })
        {
            if (File.Exists(file)) // Otherwise, there would be an error if the folder does not exist.
                File.Delete(file);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// JsonSerializer only checks the properties, but not the elements of lists and dictionaries.
    /// </summary>
    private static bool IsComplete(SavedState? state)
        => state?.Pairs.Values.All(pair => pair is not null && pair.UnsentEmails.All(email => email is not null)) == true;
}
