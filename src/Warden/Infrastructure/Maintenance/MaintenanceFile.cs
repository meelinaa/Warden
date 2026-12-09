using Warden.Application.Monitoring;

namespace Warden.Infrastructure.Maintenance;

/// <summary>
/// Reads the pairs in maintenance mode from a text file. Each line contains the name of a pair, * stands for all pairs,
/// and lines that begin with # are comments. Only someone who may change files on the server can use this mode,
/// so the API can stay read-only and needs no login.
/// </summary>
/// <param name="getPairNames">Returns the names of all pairs. Pairs can be added and removed while Warden is running.</param>
public sealed class MaintenanceFile(string path, Func<IEnumerable<string>> getPairNames, ILogger<MaintenanceFile> logger, TimeProvider timeProvider)
    : IMaintenanceMode
{
    /// <summary>
    /// How long a change must last before it counts. While a file is being saved, it can be empty or missing for a moment.
    /// </summary>
    private static readonly TimeSpan StablePeriod = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim _lock = new(initialCount: 1);
    private HashSet<string> _names = [];
    private string? _content; // Null until the file could be read for the first time
    private bool _readErrorLogged;

    /// <inheritdoc/>
    /// <remarks>
    /// If the file cannot be read, the last state remains. Without a last state, all pairs are in maintenance mode.
    /// The file exists, so someone is probably working on a service.
    /// </remarks>
    public async Task<bool> IsActiveAsync(string pairName, CancellationToken ct)
    {
        await _lock.WaitAsync(ct); // All pairs use the same file.
        try
        {
            await UpdateAsync(ct);
            return _content is null || _names.Contains("*") || _names.Contains(pairName);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task UpdateAsync(CancellationToken ct)
    {
        string? content = Read();
        if (content is null || content == _content)
            return;

        if (_content is not null)
        {
            await Task.Delay(StablePeriod, timeProvider, ct);
            if (Read() != content)
                return; // The file is still being changed, so the next check decides. Waiting longer could delay a failover.
        }

        _content = content;
        _names =
        [
            with(StringComparer.OrdinalIgnoreCase),
            .. content.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Where(line => !line.StartsWith('#'))
        ];

        IEnumerable<string> knownNames = getPairNames().Append("*");
        foreach (string name in _names.Except(knownNames, StringComparer.OrdinalIgnoreCase))
            logger.LogWarning("{Path} contains the name '{Name}', but there is no such pair.", path, name);
    }

    /// <summary>
    /// Returns the content of the file. It is empty if there is no file, and null if the file cannot be read.
    /// </summary>
    private string? Read()
    {
        try
        {
            // Other programs may still use the file, for example an editor.
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using StreamReader reader = new(stream);
            string content = reader.ReadToEnd();
            _readErrorLogged = false;
            return content;
        }
        catch (FileNotFoundException)
        {
            _readErrorLogged = false;
            return "";
        }
        catch (Exception ex)
        {
            if (!_readErrorLogged)
            {
                string consequence = _content is null
                    ? "Until this is possible, all pairs are in maintenance mode."
                    : "Until this is possible again, the maintenance mode does not change.";
                logger.LogError(ex, "{Path} cannot be read. {Consequence}", path, consequence);
            }

            _readErrorLogged = true;
            return null;
        }
    }
}
