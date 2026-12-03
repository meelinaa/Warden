using Microsoft.Extensions.Logging;
using Warden.Application.Storage;
using Warden.Domain.StateMachine;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Application.Storage;

public class StorageWriterTests
{
    private static readonly HistoryEntry Entry = new("Shop", DateTimeOffset.UnixEpoch, PairState.Healthy, PairState.Degraded, "Reason");
    private static readonly PairCheckpoint Checkpoint = new(PairState.Degraded, DateTimeOffset.UnixEpoch);

    private readonly ObservableTimeProvider _time = new(DateTimeOffset.UnixEpoch);
    private readonly FakeHistoryStore _historyStore = new();
    private readonly FakeCheckpointStore _checkpointStore = new();
    private readonly CapturingLogger<StorageWriter> _logger = new();
    private readonly PairHistory _history;
    private readonly Checkpoints _checkpoints;
    private readonly StorageWriter _sut;

    public StorageWriterTests()
    {
        _history = new PairHistory(_historyStore);
        _checkpoints = new Checkpoints(_checkpointStore, _time);
        _sut = new StorageWriter(_history, _checkpoints, _logger, _time);
    }

    private Task StopAsync() => _sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

    /// <summary>
    /// Lets the time pass until the condition is met.
    /// </summary>
    private Task SaveUntilAsync(Func<bool> condition) => Wait.UntilAsync(() =>
    {
        _time.Advance(TimeSpan.FromSeconds(1));
        return condition();
    });

    // [R]IGHT: Everything has already been loaded when the host starts the worker
    [Fact]
    public async Task StartAsync_LoadsEverything()
    {
        // Arrange
        _historyStore.Entries.Add(Entry);
        _checkpointStore.State = new SavedState(_time.Start, new Dictionary<string, SavedPair> { ["Shop"] = new(Checkpoint, []) });

        // Act
        await _sut.StartAsync(CancellationToken.None);

        // Assert
        Assert.Equal([Entry], _history.GetNewest("Shop"));
        Assert.Equal(Checkpoint, _checkpoints.GetLast("Shop"));
        Assert.Empty(_logger.Entries);
        await StopAsync();
    }

    // [E]RROR: A damaged file must not prevent the monitoring. The other file is still loaded.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartAsync_LogsErrors_AndStartsAnyway(bool isHistoryDamaged)
    {
        // Arrange
        _historyStore.Entries.Add(Entry);
        _historyStore.Error = isHistoryDamaged ? new IOException("history damaged") : null;
        _checkpointStore.State = new SavedState(_time.Start, new Dictionary<string, SavedPair> { ["Shop"] = new(Checkpoint, []) });
        _checkpointStore.Error = isHistoryDamaged ? null : new IOException("state damaged");

        // Act
        await _sut.StartAsync(CancellationToken.None);

        // Assert
        var entry = Assert.Single(_logger.Entries);
        Assert.Equal((LogLevel.Error, isHistoryDamaged
            ? "The history cannot be read (history damaged). New changes are still saved."
            : "The last state cannot be read (state damaged). Warden begins from the start, so it may repeat some alerts."), (entry.Level, entry.Message));
        Assert.Equal(isHistoryDamaged ? 0 : 1, _history.GetNewest("Shop").Count);
        Assert.Equal(isHistoryDamaged ? Checkpoint : null, _checkpoints.GetLast("Shop"));
        Assert.False(_sut.ExecuteTask!.IsCompleted);
        await StopAsync();
    }

    // [B]OUNDARY: Changes are saved after exactly one second
    [Fact]
    public async Task ExecuteAsync_SavesChanges_EverySecond()
    {
        // Arrange
        await _sut.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => _time.Waits == 1); // The timer is running
        _history.Add(Entry);
        _checkpoints.Update("Shop", Checkpoint);

        // Act
        _time.Advance(TimeSpan.FromSeconds(1) - TimeSpan.FromTicks(1));
        await Task.Delay(50); // Enough time for saving too early
        var savedTooEarly = _historyStore.Appends > 0 || _checkpointStore.Saves > 0;
        _time.Advance(TimeSpan.FromTicks(1));
        await Wait.UntilAsync(() => _historyStore.Entries.Count == 1);
        var checkpoint = _checkpointStore.State?.Pairs["Shop"].Checkpoint;
        await StopAsync();

        // Assert
        Assert.False(savedTooEarly);
        Assert.Equal([Entry], _historyStore.Entries);
        Assert.Equal(Checkpoint, checkpoint);
    }

    // [R]IGHT: The last changes while Warden is being stopped are saved as well. The clock does not move here.
    [Fact]
    public async Task StopAsync_SavesLastChanges()
    {
        // Arrange
        await _sut.StartAsync(CancellationToken.None);
        _history.Add(Entry);
        _checkpoints.Update("Shop", Checkpoint);

        // Act
        await StopAsync();

        // Assert
        Assert.Equal([Entry], _historyStore.Entries);
        Assert.Equal(Checkpoint, _checkpointStore.State?.Pairs["Shop"].Checkpoint);
        Assert.True(_sut.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Empty(_logger.Entries);
    }

    // [E]RROR: A full disk is only logged once and when it works again. Afterwards, nothing is missing.
    [Fact]
    public async Task ExecuteAsync_LogsProblemOnce_AndKeepsTrying()
    {
        // Arrange
        await _sut.StartAsync(CancellationToken.None);
        var attempts = 0;
        _historyStore.OnSave = () => Interlocked.Increment(ref attempts);
        _historyStore.Error = new IOException("disk full");

        // Act
        _history.Add(Entry);
        _checkpoints.Update("Shop", Checkpoint);
        await SaveUntilAsync(() => Volatile.Read(ref attempts) >= 3);
        _historyStore.Error = null;
        await SaveUntilAsync(() => _logger.Entries.Count >= 2);
        await StopAsync();

        // Assert
        Assert.Equal(
            [
                (LogLevel.Error, "The history or the current state cannot be saved (disk full). Warden keeps trying and still monitors all pairs. "
                    + "Until this works again, it may repeat some alerts after a restart."),
                (LogLevel.Information, "The history and the current state can be saved again.")
            ],
            _logger.Entries.Select(entry => (entry.Level, entry.Message)));
        Assert.Equal([Entry], _historyStore.Entries);
    }

    // [C]ROSS-CHECK: A problem with one file does not affect the other one
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_SavesTheOtherFile_WhenOneCannotBeSaved(bool isHistoryDamaged)
    {
        // Arrange
        await _sut.StartAsync(CancellationToken.None);
        _historyStore.Error = isHistoryDamaged ? new IOException("history damaged") : null;
        _checkpointStore.Error = isHistoryDamaged ? null : new IOException("state damaged");

        // Act
        _history.Add(Entry);
        _checkpoints.Update("Shop", Checkpoint);
        await SaveUntilAsync(() => _logger.Entries.Count == 1);
        await StopAsync();

        // Assert
        Assert.Equal(isHistoryDamaged ? (0, 1) : (1, 0), (_historyStore.Entries.Count, _checkpointStore.Saves));
        Assert.Contains(isHistoryDamaged ? "history damaged" : "state damaged", Assert.Single(_logger.Entries).Message);
    }
}
