using Microsoft.Extensions.Time.Testing;
using Warden.Domain.StateMachine;

namespace Warden.Tests.Domain.StateMachine;

public class RecoveryScheduleTests
{
    private static readonly TimeSpan FirstPause = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    private readonly FakeTimeProvider _time = new();

    private RecoverySchedule CreateSchedule(TimeSpan firstPause) => new(_time, firstPause);

    // [B]OUNDARY: The first pause starts with the first failure. Each pause is exactly twice as long as the one before, up to 30 minutes.
    [Theory]
    [InlineData(false, new double[] { 60, 120, 240, 480, 960, 1800, 1800 })]
    [InlineData(true, new double[] { 5, 10, 20, 40, 60, 60 })]
    public void IsDue_AfterGrowingPauses(bool isUrgent, double[] expectedPauses)
    {
        // Arrange
        var sut = CreateSchedule(FirstPause);

        foreach (var seconds in expectedPauses)
        {
            // Act
            sut.RegisterFailure();

            // Assert
            _time.Advance(TimeSpan.FromSeconds(seconds) - Tick);
            Assert.False(sut.IsDue(isUrgent), $"must not be due before {seconds} seconds have passed");
            _time.Advance(Tick);
            Assert.True(sut.IsDue(isUrgent), $"must be due after {seconds} seconds");
        }
    }

    // [B]OUNDARY: A configured pause of more than 30 minutes is not shortened
    [Fact]
    public void IsDue_KeepsLongConfiguredPause()
    {
        // Arrange
        var sut = CreateSchedule(TimeSpan.FromHours(2));

        for (var i = 0; i < 3; i++)
        {
            // Act
            sut.RegisterFailure();

            // Assert
            _time.Advance(TimeSpan.FromHours(2) - Tick);
            Assert.False(sut.IsDue(isUrgent: false));
            _time.Advance(Tick);
            Assert.True(sut.IsDue(isUrgent: false));
        }
    }

    // [B]OUNDARY: Only after exactly 30 healthy minutes, the pauses start from the beginning
    [Theory]
    [InlineData(false, 60, 120)]
    [InlineData(true, 5, 10)]
    public void RegisterFailure_StartsFromTheBeginning_AfterStablePeriod(bool isUrgent, double firstPause, double secondPause)
    {
        foreach (var (healthyTime, expectedPause) in new[] { (TimeSpan.FromMinutes(30) - Tick, secondPause), (TimeSpan.FromMinutes(30), firstPause) })
        {
            // Arrange
            var sut = CreateSchedule(FirstPause);
            sut.RegisterFailure();
            sut.RegisterRecovery();
            _time.Advance(healthyTime);

            // Act
            sut.RegisterFailure();

            // Assert
            _time.Advance(TimeSpan.FromSeconds(expectedPause) - Tick);
            Assert.False(sut.IsDue(isUrgent));
            _time.Advance(Tick);
            Assert.True(sut.IsDue(isUrgent));
        }
    }

    // [C]ROSS-CHECK: Only the healthy time after a recovery counts, not the duration of an outage
    [Fact]
    public void RegisterFailure_KeepsGrowing_DuringLongOutage()
    {
        // Arrange: A long healthy time, then the failover
        var sut = CreateSchedule(FirstPause);
        sut.RegisterFailure();
        sut.RegisterRecovery();
        _time.Advance(TimeSpan.FromDays(1));
        sut.RegisterFailure();

        // Act: A failed attempt, long after the last recovery
        sut.RegisterFailure();
        _time.Advance(FirstPause);

        // Assert
        Assert.False(sut.IsDue(isUrgent: false));
    }
}
