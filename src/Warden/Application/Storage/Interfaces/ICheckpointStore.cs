namespace Warden.Application.Storage;

/// <summary>
/// Saves the state of Warden permanently. Every method throws if this is not possible. Only loading can be cancelled,
/// because the last changes are saved while Warden is being stopped.
/// </summary>
public interface ICheckpointStore
{
    /// <summary>
    /// Returns the state that was saved last, or null if there is none.
    /// </summary>
    Task<SavedState?> LoadAsync(CancellationToken ct);

    /// <summary>
    /// Replaces the saved state. This is also possible while another program is reading it. If it fails, the old state is kept.
    /// </summary>
    Task SaveAsync(SavedState state);

    /// <summary>
    /// Deletes the saved state if there is one.
    /// </summary>
    Task DeleteAsync();
}
