using Microsoft.Extensions.Time.Testing;
using Warden.Application.Notifications;
using Warden.Application.Storage;
using Warden.Domain.StateMachine;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Application.Storage;

public class CheckpointsTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeCheckpointStore _store = new();
    private readonly Checkpoints _sut;
    private readonly PairCheckpoint _outage;
    private readonly UnsentEmail _email;

    public CheckpointsTests()
    {
        _sut = new Checkpoints(_store, _time);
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
}
