using Microsoft.Extensions.Time.Testing;
using Warden.Domain.StateMachine;

namespace Warden.Tests.Domain.StateMachine;

public class RetryBackoffTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly RetryBackoff _sut;

    public RetryBackoffTests()
    {
        _sut = RetryBackoff.CreateUrgent(_time, attemptsWithoutPause: 2);
    }

    // [R]IGHT: The first attempt and the first retry are allowed at once
    [Fact]
    public void IsDue_ForFirstAttemptAndFirstRetry()
    {
        // Act & Assert
        Assert.True(_sut.IsDue);
        _sut.RegisterAttempt();
        Assert.True(_sut.IsDue);
    }

    // [B]OUNDARY: After that, each pause is exactly twice as long, up to one minute
    [Fact]
    public void IsDue_AfterPausesThatGrowUpToOneMinute()
    {
        // Arrange
        _sut.RegisterAttempt();

        foreach (var seconds in new[] { 5, 10, 20, 40, 60, 60 })
        {
            // Act
            _sut.RegisterAttempt();

            // Assert
            _time.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromTicks(1));
            Assert.False(_sut.IsDue, $"must not be due before {seconds} seconds have passed");
            _time.Advance(TimeSpan.FromTicks(1));
            Assert.True(_sut.IsDue, $"must be due after {seconds} seconds");
        }
    }

    // [B]OUNDARY: Even a very long outage must not cause an overflow or a longer pause
    [Fact]
    public void IsDue_StaysAtOneMinute_AfterManyAttempts()
    {
        // Arrange
        for (var i = 0; i < 5000; i++)
            _sut.RegisterAttempt();

        // Act
        var dueBefore = _sut.IsDue;
        _time.Advance(TimeSpan.FromMinutes(1));

        // Assert
        Assert.False(dueBefore);
        Assert.True(_sut.IsDue);
    }

    // [I]NVERSE: After a reset, the pauses start from the beginning
    [Fact]
    public void Reset_AllowsNextAttemptsAtOnce()
    {
        // Arrange
        for (var i = 0; i < 4; i++)
            _sut.RegisterAttempt();

        // Act
        _sut.Reset();

        // Assert
        Assert.True(_sut.IsDue);
        _sut.RegisterAttempt();
        Assert.True(_sut.IsDue);
    }
}
