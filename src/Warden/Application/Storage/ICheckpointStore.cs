namespace Warden.Application.Storage;

/// <summary>
/// Saves the state of Warden permanently. Every method throws if this is not possible.
/// </summary>
public interface ICheckpointStore
{
    /// <summary>
    /// Returns the state that was saved last, or null if there is none.
    /// </summary>
    Task<SavedState?> LoadAsync(CancellationToken ct);

    /// <summary>
    /// Replaces the saved state. If this fails, the old one is kept.
    /// </summary>
    Task SaveAsync(SavedState state);

    /// <summary>
    /// Deletes the saved state if there is one.
    /// </summary>
    Task DeleteAsync();
}
