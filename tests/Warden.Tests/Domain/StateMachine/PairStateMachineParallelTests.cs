using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;

namespace Warden.Tests.Domain.StateMachine;

/// <summary>
/// Tests that the fallback does not keep running next to a healthy main service, because both could do the same work.
/// </summary>
public class PairStateMachineParallelTests : PairSimulation
{
    private static readonly PairPolicy Policy = new() { FailureThreshold = 3, RecoveryThreshold = 2 };

    // [B]OUNDARY: For example, both services run after a restart of the server. The fallback is only stopped once the main service is stable.
    [Theory]
    [InlineData(HealthStatus.Running)]
    [InlineData(HealthStatus.Paused)]
    public async Task RunningFallback_IsStopped_OnceMainServiceIsStable(HealthStatus fallbackStatus)
    {
        // Arrange
        _fallback.Status = fallbackStatus;
        var machine = await CreateHealthyPairAsync(Policy);

        // Act
        await TickAsync(machine);
        var stopsBelowThreshold = _fallback.Stops;
        await TickAsync(machine);
        var stopsAtThreshold = _fallback.Stops;
        await TickAsync(machine, times: 20);

        // Assert
        Assert.Equal((0, 1), (stopsBelowThreshold, stopsAtThreshold));
        Assert.Equal(1, _fallback.Stops);
        Assert.Contains("TestPair was running although the main service is healthy", Assert.Single(_fallbackStops));
        Assert.Equal(PairState.Healthy, machine.CurrentState);
        Assert.Equal(0, _main.Stops);
    }

    // [I]NVERSE: Only a fallback that is certainly running is stopped
    [Theory]
    [InlineData(HealthStatus.Stopped)]
    [InlineData(HealthStatus.Crashed)]
    [InlineData(HealthStatus.StartPending)]
    [InlineData(HealthStatus.StopPending)]
    public async Task OtherFallback_IsLeftAlone(HealthStatus fallbackStatus)
    {
        // Arrange
        _fallback.Status = fallbackStatus;
        var machine = await CreateHealthyPairAsync(Policy);

        // Act
        await TickAsync(machine, times: 20);

        // Assert
        Assert.Equal(0, _fallback.Stops);
        Assert.Empty(_fallbackStops);
    }

    // [I]NVERSE: As long as the main service is not stable, the fallback could still be needed
    [Fact]
    public async Task RunningFallback_KeepsRunning_WhileMainServiceIsNotStable()
    {
        // Arrange
        _fallback.Status = HealthStatus.Running;
        var machine = await CreateHealthyPairAsync(Policy);

        // Act
        for (var i = 0; i < 20; i++)
        {
            _main.Status = i % 2 == 0 ? HealthStatus.Running : HealthStatus.Crashed;
            await TickAsync(machine);
        }

        // Assert
        Assert.Equal(0, _fallback.Stops);
    }

    // [I]NVERSE: Targets that Warden can only check, such as "Ping" and "None", are always left alone
    [Fact]
    public async Task ObserveOnlyFallback_IsNeverStopped()
    {
        // Arrange
        _fallback.Status = HealthStatus.Running;
        _fallback.IsObserveOnly = true;
        var machine = await CreateHealthyPairAsync(Policy);

        // Act
        await TickAsync(machine, times: 20);

        // Assert
        Assert.Equal(0, _fallback.Stops);
        Assert.Empty(_fallbackStops);
    }

    // [E]RROR: A failed stop is reported once and repeated with growing pauses until it succeeds
    [Fact]
    public async Task FailedStop_IsReportedOnceAndRepeatedWithGrowingPauses()
    {
        // Arrange
        _fallback.Status = HealthStatus.Running;
        _fallback.StopError = new Exception("access denied");
        var machine = await CreateHealthyPairAsync(Policy with { RecoveryThreshold = 1 });
        var attempts = new List<double>();

        // Act
        while (Elapsed <= TimeSpan.FromSeconds(140))
        {
            var (stopsBefore, secondsSinceStart) = (_fallback.Stops, Elapsed.TotalSeconds);
            await TickAsync(machine);
            if (_fallback.Stops > stopsBefore)
                attempts.Add(secondsSinceStart);
        }
        var stopsReportedBefore = _fallbackStops.Count;
        _fallback.StopError = null;
        await TickAsync(machine, times: 20);

        // Assert
        Assert.Equal([0, 5, 10, 20, 40, 80, 140], attempts);
        Assert.Contains("could not be stopped (access denied)", Assert.Single(_failedFallbackStops));
        Assert.Equal(0, stopsReportedBefore);
        Assert.Single(_fallbackStops);
        Assert.Equal(HealthStatus.Stopped, _fallback.Status);
    }

    // [E]RROR: The stop after a recovery is repeated as well, even if the fallback is unhealthy
    [Theory]
    [InlineData(HealthStatus.Running)]
    [InlineData(HealthStatus.Crashed)]
    public async Task FailedStopAfterRecovery_IsReportedAndRepeated(HealthStatus fallbackStatus)
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        await FailOverAsync(machine);
        await RecoverWithFailingStopAsync(machine);
        var reportsAfterRecovery = _failedFallbackStops.Count;

        // Act
        _fallback.Status = fallbackStatus;
        _fallback.StopError = null;
        await TickAsync(machine, times: 2);

        // Assert
        Assert.Equal(1, reportsAfterRecovery);
        Assert.Equal(2, _fallback.Stops);
        Assert.Equal(HealthStatus.Stopped, _fallback.Status);
        Assert.Single(_fallbackStops);
    }

    // [B]OUNDARY: If the fallback stops on its own after a failed stop, for example because it was only slow, there is nothing left to do
    [Fact]
    public async Task FailedStop_IsNotRepeated_WhenFallbackStopsAnyway()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        await FailOverAsync(machine);
        await RecoverWithFailingStopAsync(machine);

        // Act
        _fallback.Status = HealthStatus.Stopped;
        await TickAsync(machine, times: 20);

        // Assert
        Assert.Equal(1, _fallback.Stops);
        Assert.Contains("TestPair is no longer running", Assert.Single(_fallbackStops));
    }

    // [C]ROSS-CHECK: After a failover, the fallback is needed again and must not be stopped
    [Fact]
    public async Task FailedStop_IsNoLongerRepeated_AfterFailover()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        await FailOverAsync(machine);
        await RecoverWithFailingStopAsync(machine);
        _fallback.StopError = null;
        var stopsBefore = _fallback.Stops;

        // Act
        await FailOverAsync(machine);
        await TickAsync(machine, times: 5);

        // Assert
        Assert.Equal(stopsBefore, _fallback.Stops);
        Assert.Equal(HealthStatus.Running, _fallback.Status);
    }

    // [C]ROSS-CHECK: Each recovery reports a new problem and repeats the stop without the long pause from before
    [Fact]
    public async Task NextFailedStop_IsReportedAgain_AndRepeatedWithoutPause()
    {
        // Arrange: After many failed attempts, the pause has grown to one minute
        var machine = await CreateHealthyPairAsync(Policy);
        await FailOverAsync(machine);
        await RecoverWithFailingStopAsync(machine);
        await TickAsync(machine, times: 40);

        // Act
        await FailOverAsync(machine);
        var stopsBefore = _fallback.Stops;
        await RecoverWithFailingStopAsync(machine);
        await TickAsync(machine);

        // Assert
        Assert.Equal(2, _failedFallbackStops.Count);
        Assert.Equal(stopsBefore + 2, _fallback.Stops); // After the recovery and with the next check
    }

    /// <summary>
    /// Lets the main service recover while the fallback cannot be stopped.
    /// </summary>
    private async Task RecoverWithFailingStopAsync(PairStateMachine machine)
    {
        _fallback.StopError = new Exception("access denied");
        _main.Status = HealthStatus.Running;

        for (var i = 0; i < 10 && machine.CurrentState != PairState.Healthy; i++)
            await TickAsync(machine);

        Assert.Equal(PairState.Healthy, machine.CurrentState);
    }
}
