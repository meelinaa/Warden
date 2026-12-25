namespace Warden.Application.Storage;

/// <summary>
/// What Warden needs to continue after a restart.
/// </summary>
/// <param name="SavedAt">Until this time, Warden was certainly running.</param>
/// <param name="Pairs">The state of every pair by its name.</param>
public sealed record SavedState(DateTimeOffset SavedAt, IReadOnlyDictionary<string, SavedPair> Pairs);
