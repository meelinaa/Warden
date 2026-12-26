using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Warden.Application.Configuration;

namespace Warden.Infrastructure.Storage;

/// <summary>
/// Saves the pairs as a JSON file. It has the same format as MonitorPairs in appsettings.json, so people can read it and copy pairs.
/// </summary>
public sealed class PairFile(string path) : IPairStore
{
    /// <summary>
    /// Like the configuration, upper and lower case do not matter, and a misspelled setting is an error instead of being ignored.
    /// Choices like EmailRecipientField are written as words, as in appsettings.json.
    /// </summary>
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // Only unsafe in HTML
        WriteIndented = true
    };

    /// <inheritdoc/>
    public string Location => path;

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MonitorPairConfig>?> LoadAsync(CancellationToken ct)
    {
        if (!File.Exists(path))
            return null;

        await using FileStream stream = File.OpenRead(path);
        SavedPairs? saved = await JsonSerializer.DeserializeAsync<SavedPairs>(stream, JsonOptions, ct);

        // JsonSerializer does not check the elements of lists.
        return saved is not null && saved.MonitorPairs.All(pair => pair is not null)
            ? saved.MonitorPairs
            : throw new JsonException("A pair is missing.");
    }

    /// <inheritdoc/>
    public Task SaveAsync(IReadOnlyList<MonitorPairConfig> pairs)
        => StorageFile.ReplaceAsync(path, stream => JsonSerializer.SerializeAsync(stream, new SavedPairs(pairs), JsonOptions));

    private sealed record SavedPairs(IReadOnlyList<MonitorPairConfig> MonitorPairs);
}
