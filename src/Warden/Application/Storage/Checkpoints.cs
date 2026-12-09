using Warden.Application.Notifications;
using Warden.Domain.StateMachine;

namespace Warden.Application.Storage;

/// <summary>
/// Knows what Warden needs to continue after a restart: the state of every pair and its unsent emails. An update never waits
/// for the disk. <see cref="StorageWriter"/> saves the changes later, and <see cref="SaveBeforeSendingAsync"/> before every email.
/// Except for loading, several threads may use this class at the same time.
/// </summary>
public sealed class Checkpoints(ICheckpointStore store, ILogger<Checkpoints> logger, TimeProvider timeProvider) : IEmailOutbox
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

    /// <summary>
    /// How often Warden tries to save the state before an email. Another program can block the file for a moment, for example a virus scanner.
    /// </summary>
    private const int MaxAttempts = 5;

    private static readonly TimeSpan RetryPause = TimeSpan.FromSeconds(1);

    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _saving = new(initialCount: 1);
    private readonly Dictionary<string, SavedPair> _pairs = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly Dictionary<string, SavedPair> _lastPairs = [with(StringComparer.OrdinalIgnoreCase)]; // From before the restart
    private DateTimeOffset? _lastSavedAt; // Also from before the restart
    private bool _hasChanged;
    private long _savedAt;

    /// <summary>
    /// Returns when the state was last saved before the restart, if Warden monitored the pair then. Until this time, it certainly checked
    /// the pair. Null if it did not monitor the pair, or if nothing was saved.
    /// </summary>
    public DateTimeOffset? GetLastSavedAt(string pairName)
    {
        lock (_lock)
            return _lastPairs.GetValueOrDefault(pairName)?.Checkpoint is null ? null : _lastSavedAt;
    }

    /// <summary>
    /// The names of all pairs from before the restart that have not been forgotten. Some of them may no longer be configured.
    /// </summary>
    public IReadOnlyList<string> LastPairNames
    {
        get
        {
            lock (_lock)
                return [.. _lastPairs.Keys];
        }
    }

    /// <summary>
    /// Loads the state from before the restart. Has to be called before all other methods.
    /// </summary>
    public async Task LoadAsync(CancellationToken ct)
    {
        if (await store.LoadAsync(ct) is not { } state)
            return;

        _lastSavedAt = state.SavedAt;
        foreach ((string pairName, SavedPair pair) in state.Pairs)
        {
            _lastPairs[pairName] = pair;

            // Otherwise, the first save would lose the emails of all pairs that have not been started yet. This does not apply to
            // the old state. If a pair was removed and added again much later, its old state would look as if it was up to date.
            if (pair.UnsentEmails.Count > 0)
                _pairs[pairName] = new SavedPair(null, pair.UnsentEmails);
        }

        _savedAt = timeProvider.GetTimestamp(); // Nothing has changed yet.
    }

    /// <summary>
    /// Returns what was known about the pair before the restart, or null if the pair has to begin from the start.
    /// If the clock was set back in the meantime, the break seems to be negative. Then, its real length is unknown.
    /// </summary>
    public PairCheckpoint? GetLast(string pairName)
    {
        if (!((timeProvider.GetUtcNow() - _lastSavedAt)?.Duration() <= MaxBreak))
            return null;

        lock (_lock)
            return _lastPairs.GetValueOrDefault(pairName)?.Checkpoint;
    }

    /// <summary>
    /// Returns the emails that had not been sent before the restart. They are also needed after a long break.
    /// </summary>
    public IReadOnlyList<UnsentEmail> GetLastUnsentEmails(string pairName)
    {
        lock (_lock)
            return _lastPairs.GetValueOrDefault(pairName)?.UnsentEmails ?? [];
    }

    /// <summary>
    /// Forgets the state of a pair that is no longer monitored, for example because it has been removed. If it is added again,
    /// it begins from the start, and its old emails are not sent a second time. Unsent emails are kept until they have been sent.
    /// </summary>
    public void Forget(string pairName)
    {
        lock (_lock)
            _lastPairs.Remove(pairName);

        Update(pairName, pair => pair with { Checkpoint = null });
    }

    /// <summary>
    /// Updates the state of a pair. If there is a new email that belongs to it, the email has to be updated first.
    /// If Warden crashes in between, it repeats an alert in the worst case. The other way round, the alert could get lost.
    /// </summary>
    public void Update(string pairName, PairCheckpoint checkpoint) => Update(pairName, pair => pair with { Checkpoint = checkpoint });

    /// <inheritdoc/>
    public void Update(string pairName, IReadOnlyList<UnsentEmail> unsentEmails) => Update(pairName, pair => pair with { UnsentEmails = unsentEmails });

    /// <summary>
    /// Saves the state if it has changed or was last saved a minute ago. If this fails, it is repeated the next time.
    /// </summary>
    public async Task SaveAsync()
    {
        await _saving.WaitAsync();
        try
        {
            await SaveNowAsync();
        }
        finally
        {
            _saving.Release();
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// If this is not possible, for example because the disk is full, the old state is deleted, so it cannot hide an outage.
    /// After a restart, Warden then begins from the start.
    /// </remarks>
    public async Task SaveBeforeSendingAsync()
    {
        for (int attempt = 1; ; attempt++)
        {
            await _saving.WaitAsync(); // Also for deleting. Otherwise, this could delete a state that has just been saved.
            try
            {
                await SaveNowAsync();
                return;
            }
            catch (Exception) when (attempt < MaxAttempts)
            {
                // There is another attempt.
            }
            catch (Exception)
            {
                await DeleteAsync();
                return;
            }
            finally
            {
                _saving.Release();
            }

            await Task.Delay(RetryPause, timeProvider);
        }
    }

    private async Task SaveNowAsync()
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        bool wasJustSaved = timeProvider.GetElapsedTime(_savedAt) < SaveInterval;
        SavedState state;

        lock (_lock)
        {
            if (!_hasChanged && (wasJustSaved || _pairs.Count == 0))
                return;

            state = new SavedState(now, new Dictionary<string, SavedPair>(_pairs));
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
            throw; // StorageWriter logs this, because it has the same problem.
        }
    }

    private async Task DeleteAsync()
    {
        try
        {
            await store.DeleteAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The state can neither be saved nor deleted ({Error}). If Warden is restarted before this works again, "
                + "first delete all files in its data folder that begin with \"checkpoint\". Otherwise, Warden may not report a new outage.", ex.Message);
        }
    }

    private void Update(string pairName, Func<SavedPair, SavedPair> update)
    {
        lock (_lock)
        {
            SavedPair oldPair = _pairs.GetValueOrDefault(pairName) ?? new SavedPair(null, []);
            SavedPair newPair = update(oldPair);
            if (newPair == oldPair)
                return;

            _hasChanged = true;
            if (newPair is { Checkpoint: null, UnsentEmails.Count: 0 })
                _pairs.Remove(pairName); // For example, the last email of a pair that is no longer configured has been sent.
            else
                _pairs[pairName] = newPair;
        }
    }
}
