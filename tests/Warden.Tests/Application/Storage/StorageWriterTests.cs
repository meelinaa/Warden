using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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
        _history = new PairHistory(_historyStore, NullLogger<PairHistory>.Instance);
        _checkpoints = new Checkpoints(_checkpointStore, NullLogger<Checkpoints>.Instance, _time);
        _sut = new StorageWriter(_history, _checkpoints, _logger, _time);
    }

    private Task StopAsync() => _sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

    /// <summary>
    /// Lets the time pass until the condition is met.
    /// </summary>
    private Task WaitUntilAsync(Func<bool> condition) => Wait.UntilAsync(() =>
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

    // [E]RROR: A file that cannot be read must not prevent the monitoring. The other file is still loaded.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartAsync_LogsErrors_AndStartsAnyway(bool isHistoryLocked)
    {
        // Arrange
        _historyStore.Entries.Add(Entry);
        _historyStore.Error = isHistoryLocked ? new IOException("history locked") : null;
        _checkpointStore.State = new SavedState(_time.Start, new Dictionary<string, SavedPair> { ["Shop"] = new(Checkpoint, []) });
        _checkpointStore.Error = isHistoryLocked ? null : new IOException("state locked");

        // Act
        var start = _sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => start.IsCompleted);
        await start;

        // Assert
        var entry = Assert.Single(_logger.Entries);
        Assert.Equal((LogLevel.Error, isHistoryLocked
            ? "The history cannot be read (history locked). New changes are still saved."
            : "The last state cannot be read (state locked). Warden begins from the start, so it may repeat some alerts. "
                + "Emails that have not been sent yet are lost."), (entry.Level, entry.Message));
        Assert.Equal(isHistoryLocked ? 0 : 1, _history.GetNewest("Shop").Count);
        Assert.Equal(isHistoryLocked ? Checkpoint : null, _checkpoints.GetLast("Shop"));
        Assert.False(_sut.ExecuteTask!.IsCompleted);
        await StopAsync();
    }

    // [B]OUNDARY: Another program can block a file for a moment. Warden tries to load it up to five times, once per second.
    // Otherwise, it would replace the file soon, and its emails would be lost.
    [Theory]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public async Task StartAsync_WaitsForBlockedFile(int failedAttempts, bool isLoaded)
    {
        // Arrange
        _checkpointStore.State = new SavedState(_time.Start, new Dictionary<string, SavedPair> { ["Shop"] = new(Checkpoint, []) });
        _checkpointStore.Error = new IOException("file in use");
        var attempts = 0;
        _checkpointStore.OnLoad = () =>
        {
            if (++attempts > failedAttempts)
                _checkpointStore.Error = null;
        };

        // Act
        var start = _sut.StartAsync(CancellationToken.None);
        for (var pause = 1; pause <= 4; pause++)
        {
            await Wait.UntilAsync(() => _time.Waits == pause);
            Assert.Equal((pause, false), (attempts, start.IsCompleted));
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        await start.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal((5, isLoaded ? Checkpoint : null, isLoaded ? 0 : 1), (attempts, _checkpoints.GetLast("Shop"), _logger.Entries.Count));
        await StopAsync();
    }

    // [I]NVERSE: If the start is cancelled, nothing is wrong with the files. The log must not say that emails are lost.
    // The last attempt is the critical one, because its error is not followed by a pause, which would end the start.
    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public async Task StartAsync_LogsNoError_WhenCancelled(int attempt)
    {
        // Arrange
        using var starting = new CancellationTokenSource();
        _checkpointStore.Error = new IOException("file in use");
        var attempts = 0;
        _checkpointStore.OnLoad = () =>
        {
            if (++attempts < attempt)
                return;

            starting.Cancel();
            _checkpointStore.Error = new OperationCanceledException(starting.Token);
        };

        // Act
        var start = _sut.StartAsync(starting.Token);
        for (var pause = 1; pause < attempt; pause++)
        {
            await Wait.UntilAsync(() => _time.Waits == pause);
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(attempt, attempts);
        Assert.Empty(_logger.Entries);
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

    // [B]OUNDARY: There is no later attempt, so the last save is also tried up to five times
    [Theory]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public async Task StopAsync_RepeatsLastSave_WhenAFileIsBlocked(int failedAttempts, bool isSaved)
    {
        // Arrange
        await _sut.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => _time.Waits == 1); // The timer is running
        _historyStore.Error = new IOException("file in use");
        var attempts = 0;
        _historyStore.OnSave = () =>
        {
            if (++attempts > failedAttempts)
                _historyStore.Error = null;
        };
        _history.Add(Entry);

        // Act
        var stop = _sut.StopAsync(CancellationToken.None);
        for (var pause = 1; pause <= 4; pause++)
        {
            await Wait.UntilAsync(() => _time.Waits == 1 + pause);
            Assert.Equal((pause, false), (attempts, stop.IsCompleted));
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        await stop.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal((5, isSaved ? 1 : 0), (attempts, _historyStore.Entries.Count));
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
        await WaitUntilAsync(() => Volatile.Read(ref attempts) >= 3);
        _historyStore.Error = null;
        await WaitUntilAsync(() => _logger.Entries.Count >= 2);
        await StopAsync();

        // Assert
        Assert.Equal(
            [
                (LogLevel.Error, "The history or the current state cannot be saved (disk full). Warden keeps trying and still monitors all pairs. "
                    + "If it is restarted before this works again, it may repeat some alerts, and emails that have not been sent yet may be lost."),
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
        await WaitUntilAsync(() => _logger.Entries.Count == 1);
        var stop = StopAsync();
        await WaitUntilAsync(() => stop.IsCompleted);
        await stop;

        // Assert
        Assert.Equal(isHistoryDamaged ? (0, 1) : (1, 0), (_historyStore.Entries.Count, _checkpointStore.Saves));
        Assert.Contains(isHistoryDamaged ? "history damaged" : "state damaged", Assert.Single(_logger.Entries).Message);
    }
}
