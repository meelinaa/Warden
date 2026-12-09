using Microsoft.Extensions.Logging;
using Warden.Application.Notifications;
using Warden.Application.Storage;
using Warden.Domain.StateMachine;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Application.Storage;

public class CheckpointsTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    private readonly ObservableTimeProvider _time = new(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeCheckpointStore _store = new();
    private readonly CapturingLogger<Checkpoints> _logger = new();
    private readonly Checkpoints _sut;
    private readonly PairCheckpoint _outage;
    private readonly UnsentEmail _email;

    public CheckpointsTests()
    {
        _sut = new Checkpoints(_store, _logger, _time);
        _outage = new PairCheckpoint(PairState.FallbackActive, _time.Start - TimeSpan.FromDays(1));
        _email = new UnsentEmail("MAIN SERVICE CRASHED", "text", _time.Start);
    }

    // [B]OUNDARY: After a break of more than an hour, Warden does not know what has happened in the meantime.
    // The unsent emails are still needed.
    [Fact]
    public async Task GetLast_ReturnsCheckpoint_AfterABreakOfAtMostOneHour()
    {
        // Arrange
        _store.State = new SavedState(_time.Start, new Dictionary<string, SavedPair> { ["Shop"] = new(_outage, [_email]) });
        await _sut.LoadAsync(CancellationToken.None);

        // Act & Assert
        _time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(_outage, _sut.GetLast("Shop"));
        Assert.Equal([_email], _sut.GetLastUnsentEmails("Shop"));

        _time.Advance(Tick);
        Assert.Null(_sut.GetLast("Shop"));
        Assert.Equal([_email], _sut.GetLastUnsentEmails("Shop"));
    }

    // [B]OUNDARY: If the clock was set back, Warden seems to start before it was stopped. The real length of the break is unknown,
    // so the same limit applies. The case of the name does not matter, like in the settings.
    [Theory]
    [InlineData(60, true)]
    [InlineData(61, false)]
    public async Task GetLast_ReturnsCheckpoint_OnlyIfTheClockWasNotSetBackTooFar(int minutes, bool isExpected)
    {
        // Arrange
        _store.State = new SavedState(_time.Start + TimeSpan.FromMinutes(minutes), new Dictionary<string, SavedPair> { ["Shop"] = new(_outage, []) });

        // Act
        await _sut.LoadAsync(CancellationToken.None);

        // Assert
        Assert.Equal(isExpected ? _outage : null, _sut.GetLast("SHOP"));
    }

    // [E]RROR: Warden can crash after its first save, before all pairs have been started. Their emails must not get lost.
    // Their old state is not kept. Otherwise, it could look up to date much later, for example if a pair was removed and added again.
    [Fact]
    public async Task LoadAsync_KeepsUnsentEmails_UntilTheyHaveBeenSent()
    {
        // Arrange
        _store.State = new SavedState(_time.Start, new Dictionary<string, SavedPair>
        {
            ["Shop"] = new(_outage, []),
            ["Payment"] = new(_outage, [_email]),
            ["Removed"] = new(_outage, [])
        });
        await _sut.LoadAsync(CancellationToken.None);
        await _sut.SaveAsync(); // Nothing has changed yet.
        var savesAfterLoading = _store.Saves;

        // Act & Assert
        _sut.Update("shop", _outage);
        await _sut.SaveAsync();
        Assert.Equal((0, 1), (savesAfterLoading, _store.Saves));
        Assert.Equal(["Payment", "shop"], _store.State!.Pairs.Keys.Order());
        Assert.Equal((null, _email), (_store.State.Pairs["Payment"].Checkpoint, Assert.Single(_store.State.Pairs["Payment"].UnsentEmails)));

        _sut.Update("PAYMENT", []);
        await _sut.SaveAsync();
        Assert.Equal(["shop"], _store.State.Pairs.Keys);
        Assert.Equal(["Payment", "Removed", "Shop"], _sut.LastPairNames.Order());
    }

    // [B]OUNDARY: Even if there is nothing left, this must be saved. Otherwise, the old emails would be sent again after every restart.
    [Fact]
    public async Task SaveAsync_AlsoSavesThatNothingIsLeft()
    {
        // Arrange
        _store.State = new SavedState(_time.Start, new Dictionary<string, SavedPair> { ["Removed"] = new(null, [_email]) });
        await _sut.LoadAsync(CancellationToken.None);

        // Act
        _sut.Update("Removed", []);
        await _sut.SaveAsync();
        _time.Advance(TimeSpan.FromHours(1));
        await _sut.SaveAsync();

        // Assert
        Assert.Empty(_store.State.Pairs);
        Assert.Equal(1, _store.Saves);
    }

    // [B]OUNDARY: Nothing is known about new pairs, or if Warden is started for the first time
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetLast_ReturnsNothing_ForUnknownPairs(bool isFirstStart)
    {
        // Arrange
        _store.State = isFirstStart ? null : new SavedState(_time.Start, new Dictionary<string, SavedPair> { ["Shop"] = new(_outage, [_email]) });

        // Act
        await _sut.LoadAsync(CancellationToken.None);

        // Assert
        Assert.Null(_sut.GetLast("Payment"));
        Assert.Empty(_sut.GetLastUnsentEmails("Payment"));
    }

    // [R]IGHT: The state and the emails of all pairs are saved together
    [Fact]
    public async Task SaveAsync_SavesEverything()
    {
        // Arrange
        var healthy = new PairCheckpoint(PairState.Healthy, _time.Start);

        // Act
        _sut.Update("Shop", [_email]);
        _sut.Update("Shop", _outage);
        _sut.Update("Payment", healthy);
        _time.Advance(TimeSpan.FromSeconds(5));
        await _sut.SaveAsync();

        // Assert
        Assert.Equal(_time.Start + TimeSpan.FromSeconds(5), _store.State?.SavedAt);
        Assert.Equal((_outage, _email), (_store.State?.Pairs["Shop"].Checkpoint, Assert.Single(_store.State!.Pairs["Shop"].UnsentEmails)));
        Assert.Equal(healthy, _store.State.Pairs["Payment"].Checkpoint);
        Assert.Empty(_store.State.Pairs["Payment"].UnsentEmails);
        Assert.Equal(2, _store.State.Pairs.Count);
    }

    // [C]ROSS-CHECK: A saved state does not change any more, because it may still be written
    [Fact]
    public async Task SaveAsync_IsNotAffectedByLaterChanges()
    {
        // Arrange
        _sut.Update("Shop", _outage);
        _store.OnSave = () => _sut.Update("Payment", _outage);

        // Act
        await _sut.SaveAsync();
        var firstState = _store.State;
        _store.OnSave = null;
        await _sut.SaveAsync();

        // Assert
        Assert.Equal(["Shop"], firstState?.Pairs.Keys);
        Assert.Equal(["Shop", "Payment"], _store.State?.Pairs.Keys);
    }

    // [B]OUNDARY: Without changes, the state is only saved once a minute. It then shows until when Warden was running.
    [Fact]
    public async Task SaveAsync_OnlySavesChanges_ButAtLeastEveryMinute()
    {
        // Arrange
        await _sut.SaveAsync(); // Without pairs, there is nothing to save
        var savesWithoutPairs = _store.Saves;
        _sut.Update("Shop", _outage);
        await _sut.SaveAsync();

        // Act & Assert
        _sut.Update("Shop", _outage with { }); // The same values
        _time.Advance(TimeSpan.FromMinutes(1) - Tick);
        await _sut.SaveAsync();
        Assert.Equal((0, 1), (savesWithoutPairs, _store.Saves));

        _time.Advance(Tick);
        await _sut.SaveAsync();
        await _sut.SaveAsync();
        Assert.Equal((2, _time.Start + TimeSpan.FromMinutes(1)), (_store.Saves, _store.State?.SavedAt));

        _sut.Update("Shop", _outage with { IsFallbackFailureReported = true });
        await _sut.SaveAsync();
        Assert.Equal(3, _store.Saves);

        _sut.Update("Shop", [_email]);
        await _sut.SaveAsync();
        Assert.Equal(4, _store.Saves);
    }

    // [E]RROR: If saving fails, it is repeated the next time. This does not wait for the next change or the next minute.
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // Only a minute has passed
    public async Task SaveAsync_IsRepeated_AfterAnError(bool hasChanged)
    {
        // Arrange
        _sut.Update("Shop", new PairCheckpoint(PairState.Degraded, _time.Start));
        await _sut.SaveAsync();

        var expected = hasChanged ? _outage : new PairCheckpoint(PairState.Degraded, _time.Start);
        _time.Advance(hasChanged ? TimeSpan.FromSeconds(1) : TimeSpan.FromMinutes(1));
        _sut.Update("Shop", expected);

        _store.Error = new IOException("disk full");
        await Assert.ThrowsAsync<IOException>(_sut.SaveAsync);

        // Act
        _store.Error = null;
        await _sut.SaveAsync();
        await _sut.SaveAsync();

        // Assert
        Assert.Equal(2, _store.Saves);
        Assert.Equal((expected, _time.GetUtcNow()), (_store.State!.Pairs["Shop"].Checkpoint, _store.State.SavedAt));
    }

    // [R]IGHT: Before an email is sent, everything is saved at once. If several emails are sent at the same time, one save is enough.
    // The saves must not overlap, because they use the same file.
    [Fact]
    public async Task SaveBeforeSendingAsync_SavesOnce_WithoutOverlapping()
    {
        // Arrange
        var (saving, overlaps) = (0, 0);
        _store.OnSave = () =>
        {
            overlaps += Interlocked.Increment(ref saving) > 1 ? 1 : 0;
            Thread.Sleep(50);
            Interlocked.Decrement(ref saving);
        };
        _sut.Update("Shop", [_email]);
        _sut.Update("Shop", _outage);

        // Act
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(_sut.SaveBeforeSendingAsync)).Append(_sut.SaveAsync()));

        // Assert
        Assert.Equal((1, 0), (_store.Saves, overlaps));
        Assert.Equal((_outage, _email), (_store.State!.Pairs["Shop"].Checkpoint, Assert.Single(_store.State.Pairs["Shop"].UnsentEmails)));
    }

    // [E]RROR: Another program can block the file for a moment. Warden tries to save it up to five times, once per second.
    // If this does not work, the old state has to be deleted. Otherwise, it could hide an outage after a restart.
    [Theory]
    [InlineData(1, true)]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public async Task SaveBeforeSendingAsync_DeletesOldState_AfterFiveAttempts(int failedAttempts, bool isSaved)
    {
        // Arrange
        var oldState = new SavedState(_time.Start, new Dictionary<string, SavedPair>());
        _store.State = oldState;
        _store.Error = new IOException("file in use");
        var attempts = 0;
        _store.OnSave = () =>
        {
            if (++attempts > failedAttempts)
                _store.Error = null;
        };
        _sut.Update("Shop", _outage);

        // Act
        var save = _sut.SaveBeforeSendingAsync();
        for (var pause = 1; pause <= Math.Min(failedAttempts, 4); pause++)
        {
            await Wait.UntilAsync(() => _time.Waits == pause);
            Assert.Equal((pause, oldState), (attempts, _store.State));
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        await save.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(isSaved ? (1, 0, _outage) : (0, 1, null), (_store.Saves, _store.Deletions, _store.State?.Pairs["Shop"].Checkpoint));
        Assert.Empty(_logger.Entries); // StorageWriter logs this problem.

        await _sut.SaveAsync();
        Assert.Equal((1, _outage), (_store.Saves, _store.State?.Pairs["Shop"].Checkpoint)); // The next attempt saves everything.
    }

    // [E]RROR: If the old state cannot be deleted either, the email still has to be sent. The log says what can happen.
    [Fact]
    public async Task SaveBeforeSendingAsync_LogsError_WhenOldStateCannotBeDeleted()
    {
        // Arrange
        (_store.Error, _store.DeleteError) = (new IOException("file in use"), new IOException("access denied"));
        _sut.Update("Shop", _outage);

        // Act
        var save = _sut.SaveBeforeSendingAsync();
        await Wait.UntilAsync(() =>
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            return save.IsCompleted;
        });
        await save;

        // Assert
        Assert.Equal((LogLevel.Error, "The state can neither be saved nor deleted (access denied). If Warden is restarted before this works again, "
            + "first delete all files in its data folder that begin with \"checkpoint\". Otherwise, Warden may not report a new outage."),
            Assert.Single(_logger.Entries.Select(entry => (entry.Level, entry.Message))));
    }

    // [R]IGHT: A removed pair begins from the start if it is added again, and its old emails are not sent a second time.
    // Its unsent emails are kept until they have been sent.
    [Fact]
    public async Task Forget_RemovesStateOfPair_ButKeepsUnsentEmails()
    {
        // Arrange
        _store.State = new SavedState(_time.Start, new Dictionary<string, SavedPair> { ["Shop"] = new(_outage, [_email]) });
        await _sut.LoadAsync(CancellationToken.None);
        _sut.Update("Shop", _outage);

        // Act
        _sut.Forget("SHOP");
        await _sut.SaveAsync();

        // Assert
        Assert.Null(_sut.GetLast("Shop"));
        Assert.Empty(_sut.GetLastUnsentEmails("Shop"));
        Assert.Empty(_sut.LastPairNames);
        var saved = _store.State!.Pairs["Shop"];
        Assert.Null(saved.Checkpoint);
        Assert.Equal([_email], saved.UnsentEmails);
    }
}
