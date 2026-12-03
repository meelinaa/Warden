using Warden.Application.Notifications;
using Warden.Domain.StateMachine;

namespace Warden.Application.Storage;

/// <summary>
/// Knows what Warden needs to continue after a restart: the state of every pair and its unsent emails. An update never waits
/// for the disk, because <see cref="StorageWriter"/> saves the changes later. Several threads may update the pairs at the same time.
/// </summary>
public sealed class Checkpoints(ICheckpointStore store, TimeProvider timeProvider)
{
    /// <summary>
    /// After a longer break, Warden begins from the start, because it does not know what has happened in the meantime.
    /// For example, a service may have been repaired and then failed again, so this has to be reported again.
    /// </summary>
    private static readonly TimeSpan MaxBreak = TimeSpan.FromHours(1);

    /// <summary>
    /// How often the state is saved without any changes. After a crash, Warden therefore knows how long it was not running.
    /// </summary>
    private static readonly TimeSpan SaveInterval = TimeSpan.FromMinutes(1);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, SavedPair> _pairs = [];
    private SavedState? _lastState; // From before the restart
    private bool _hasChanged;
    private long _savedAt;

    /// <summary>
    /// Loads the state from before the restart. Has to be called before all other methods.
    /// </summary>
    public async Task LoadAsync(CancellationToken ct) => _lastState = await store.LoadAsync(ct);

    /// <summary>
    /// Returns what was known about the pair before the restart, or null if the pair has to begin from the start.
    /// </summary>
    public PairCheckpoint? GetLast(string pairName)
        => timeProvider.GetUtcNow() - _lastState?.SavedAt <= MaxBreak ? FindLastPair(pairName)?.Checkpoint : null;

    /// <summary>
    /// Returns the emails that had not been sent before the restart. They are also needed after a long break.
    /// </summary>
    public IReadOnlyList<UnsentEmail> GetLastUnsentEmails(string pairName) => FindLastPair(pairName)?.UnsentEmails ?? [];

    /// <summary>
    /// The unsent emails have to be updated first. If Warden crashes in between, it repeats an alert in the worst case.
    /// The other way round, the alert could get lost.
    /// </summary>
    public void Update(string pairName, PairCheckpoint checkpoint) => Update(pairName, pair => pair with { Checkpoint = checkpoint });

    public void Update(string pairName, IReadOnlyList<UnsentEmail> unsentEmails) => Update(pairName, pair => pair with { UnsentEmails = unsentEmails });

    /// <summary>
    /// Saves the state if it has changed or was last saved a minute ago. If this fails, it is repeated the next time.
    /// Must not be called several times at once.
    /// </summary>
    public async Task SaveAsync()
    {
        SavedState state;
        lock (_lock)
        {
            if (_pairs.Count == 0 || (!_hasChanged && timeProvider.GetElapsedTime(_savedAt) < SaveInterval))
                return;

            state = new SavedState(timeProvider.GetUtcNow(), new Dictionary<string, SavedPair>(_pairs));
            _hasChanged = false;
        }

        try
        {
            await store.SaveAsync(state);
            _savedAt = timeProvider.GetTimestamp();
        }
        catch
        {
            lock (_lock)
                _hasChanged = true;
            throw;
        }
    }

    private SavedPair? FindLastPair(string pairName) => _lastState?.Pairs.GetValueOrDefault(pairName);

    private void Update(string pairName, Func<SavedPair, SavedPair> update)
    {
        lock (_lock)
        {
            SavedPair oldPair = _pairs.GetValueOrDefault(pairName) ?? new SavedPair(null, []);
            SavedPair newPair = update(oldPair);
            if (newPair == oldPair)
                return;

            _pairs[pairName] = newPair;
            _hasChanged = true;
        }
    }
}
