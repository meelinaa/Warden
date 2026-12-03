using Warden.Application.Storage;

namespace Warden.Tests.TestDoubles;

/// <summary>
/// Keeps the saved state in memory.
/// </summary>
public sealed class FakeCheckpointStore : ICheckpointStore
{
    public SavedState? State { get; set; }

    /// <summary>
    /// If set, every operation fails with this error.
    /// </summary>
    public Exception? Error { get; set; }

    /// <summary>
    /// Is called while the state is being saved.
    /// </summary>
    public Action? OnSave { get; set; }

    public int Saves { get; private set; }

    public Task<SavedState?> LoadAsync(CancellationToken ct)
        => Error is null ? Task.FromResult(State) : Task.FromException<SavedState?>(Error);

    public async Task SaveAsync(SavedState state)
    {
        await Task.Yield();
        OnSave?.Invoke();
        if (Error is not null)
            throw Error;

        State = state;
        Saves++;
    }
}
