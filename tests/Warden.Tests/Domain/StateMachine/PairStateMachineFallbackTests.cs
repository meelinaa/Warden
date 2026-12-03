using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;

namespace Warden.Tests.Domain.StateMachine;

/// <summary>
/// Tests what happens when the fallback itself fails while it replaces the main service.
/// </summary>
public class PairStateMachineFallbackTests : PairSimulation
{
    private Task<PairStateMachine> CreateHealthyPairAsync(int failureThreshold = 3, int recoveryThreshold = 2)
        => CreateHealthyPairAsync(new PairPolicy
        {
            FailureThreshold = failureThreshold,
            RecoveryThreshold = recoveryThreshold,
            AutomaticRecovery = false
        });

    // [E]RROR: A failed start is reported at once and repeated with the next check
    [Fact]
    public async Task FailedStart_IsReportedAndRetriedOnNextCheck()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync();
        _fallback.StartError = new Exception("port in use");

        // Act
        await FailOverAsync(machine);
        var failuresAfterFailover = _failures.ToList();
        _fallback.StartError = null;
        await TickAsync(machine);

        // Assert
        Assert.Contains("could not be started (port in use)", Assert.Single(failuresAfterFailover));
        Assert.Contains("Failed to start fallback target for 'TestPair': port in use", Assert.Single(_failedOperations));
        Assert.Equal(2, _fallback.Starts);
        Assert.Equal(HealthStatus.Running, _fallback.Status);
    }

    // [R]IGHT: Once the fallback is stable again, this is reported once
    [Fact]
    public async Task RecoveredFallback_IsReportedOnce_AfterRecoveryThreshold()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(recoveryThreshold: 2);
        _fallback.StartError = new Exception("port in use");
        await FailOverAsync(machine);
        _fallback.StartError = null;
        await TickAsync(machine); // Starts the fallback

        // Act
        await TickAsync(machine); // First successful check
        var recoveriesBelowThreshold = _recoveries.Count;
        await TickAsync(machine, times: 10);

        // Assert
        Assert.Equal(0, recoveriesBelowThreshold);
        Assert.Contains("TestPair is running again", Assert.Single(_recoveries));
        Assert.Single(_failures);
        Assert.Equal(2, _fallback.Starts);
    }

    // [B]OUNDARY: The pauses between start attempts grow, the admin only gets one alert
    [Fact]
    public async Task FailedStart_IsRetriedWithGrowingPauses_ButReportedOnce()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(failureThreshold: 1);
        _fallback.StartError = new Exception("port in use");
        _main.Status = HealthStatus.Crashed;

        // Act
        var attempts = await RecordStartsAsync(machine, _fallback, untilSecond: 200);

        // Assert
        Assert.Equal([0, 5, 10, 20, 40, 80, 140, 200], attempts);
        Assert.Single(_failures);
    }

    // [E]RROR: A fallback that fails later is reported once and started again. If it is running but unhealthy, it has to be stopped first.
    [Theory]
    [InlineData(HealthStatus.Stopped, 0)]
    [InlineData(HealthStatus.Paused, 0)]
    [InlineData(HealthStatus.Crashed, 1)]
    public async Task FailingFallback_IsReportedAndStartedAgain_AtFailureThreshold(HealthStatus failedStatus, int expectedStops)
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(failureThreshold: 3);
        await FailOverAsync(machine);
        await TickAsync(machine, times: 5);
        _fallback.Status = failedStatus;

        // Act
        await TickAsync(machine, times: 2);
        var (failuresBelowThreshold, startsBelowThreshold) = (_failures.Count, _fallback.Starts);
        await TickAsync(machine);

        // Assert
        Assert.Equal((0, 1), (failuresBelowThreshold, startsBelowThreshold));
        Assert.Contains($"is down (status: {failedStatus})", Assert.Single(_failures));
        Assert.Equal((expectedStops, 2), (_fallback.Stops, _fallback.Starts));
        Assert.Equal(HealthStatus.Running, _fallback.Status);
    }

    // [B]OUNDARY: Services that depend on the fallback are started once it is stable. After a restart, this happens again.
    [Fact]
    public async Task DependentsOfFallback_AreStartedOnceAfterEachStart()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(failureThreshold: 3, recoveryThreshold: 2);
        await FailOverAsync(machine);

        // Act
        await TickAsync(machine); // First successful check
        var startsBelowThreshold = _fallback.DependentStarts;
        await TickAsync(machine, times: 10);
        var startsWhenStable = _fallback.DependentStarts;
        _fallback.Status = HealthStatus.Crashed; // It hangs, so it is restarted
        await TickAsync(machine, times: 10);

        // Assert
        Assert.Equal((0, 1), (startsBelowThreshold, startsWhenStable));
        Assert.Equal((1, 2), (_fallback.Stops, _fallback.DependentStarts));
    }

    // [E]RROR: A problem with a dependent service is reported, but it is no failure of the fallback
    [Fact]
    public async Task FailedStartOfFallbackDependents_IsOnlyReported()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync();
        _fallback.DependentsError = new Exception("Reports could not be started");
        await FailOverAsync(machine);

        // Act
        await TickAsync(machine, times: 10);

        // Assert
        Assert.Contains("Failed to start dependents of fallback target for 'TestPair': Reports", Assert.Single(_failedOperations));
        Assert.Empty(_failures);
    }

    // [B]OUNDARY: If the restart does not help, the cause is probably elsewhere. More restarts could even do harm.
    [Fact]
    public async Task HangingFallback_IsOnlyRestartedOnce_UntilItIsStableAgain()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(failureThreshold: 3, recoveryThreshold: 2);
        await FailOverAsync(machine);
        await TickAsync(machine, times: 5);

        // Act: The restart does not help
        _fallback.StatusAfterStart = HealthStatus.Crashed;
        _fallback.Status = HealthStatus.Crashed;
        await TickAsync(machine, times: 40);
        var stopsInFirstFailure = _fallback.Stops;

        // Act: The fallback is stable again and then hangs once more
        _fallback.Status = HealthStatus.Running;
        await TickAsync(machine, times: 5);
        _fallback.Status = HealthStatus.Crashed;
        await TickAsync(machine, times: 40);

        // Assert
        Assert.Equal(1, stopsInFirstFailure);
        Assert.Equal(2, _fallback.Stops);
        Assert.Equal(2, _failures.Count);
    }

    // [B]OUNDARY: A fallback that gets stuck, for example while stopping, is restarted as well
    [Fact]
    public async Task StuckFallback_IsRestarted_AfterPendingTimeout()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(failureThreshold: 3, recoveryThreshold: 2);
        await FailOverAsync(machine);
        await TickAsync(machine, times: 5);

        // Act
        _fallback.Status = HealthStatus.StopPending;
        await TickAsync(machine, times: 15); // Timeout after 60 seconds, then three failed checks

        // Assert
        Assert.Equal((1, 2), (_fallback.Stops, _fallback.Starts));
        Assert.Equal(HealthStatus.Running, _fallback.Status);
    }

    // [E]RROR: If stopping the hanging fallback fails, it is still started
    [Fact]
    public async Task HangingFallback_IsStarted_EvenIfItCannotBeStopped()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(failureThreshold: 1, recoveryThreshold: 1);
        await FailOverAsync(machine);
        await TickAsync(machine);
        _fallback.StopError = new Exception("access denied");
        _fallback.Status = HealthStatus.Crashed;

        // Act
        await TickAsync(machine);

        // Assert
        Assert.Contains("Failed to stop fallback target for 'TestPair': access denied", Assert.Single(_failedOperations));
        Assert.Equal((1, 2), (_fallback.Stops, _fallback.Starts));
    }

    // [B]OUNDARY: A fallback that may only need more time to start must not be interrupted
    [Fact]
    public async Task VerySlowStartingFallback_IsReportedButNotStopped()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(failureThreshold: 3, recoveryThreshold: 2);
        _fallback.StatusAfterStart = HealthStatus.Crashed; // The process runs, but its health check still fails

        // Act
        await FailOverAsync(machine);
        await TickAsync(machine, times: 40);

        // Assert
        Assert.Single(_failures);
        Assert.Equal(0, _fallback.Stops);
    }

    // [E]RROR: An unhealthy fallback that is already running needs a fresh start, for example if it did not get its port before.
    // All others are only started: a running one may already do the work, and a paused one is continued.
    [Theory]
    [InlineData(HealthStatus.Crashed, 1)]
    [InlineData(HealthStatus.Running, 0)]
    [InlineData(HealthStatus.Paused, 0)]
    [InlineData(HealthStatus.Stopped, 0)]
    public async Task UnhealthyFallback_IsRestartedAtFailover(HealthStatus fallbackStatus, int expectedStops)
    {
        // Arrange
        var machine = await CreateHealthyPairAsync();
        _fallback.Status = fallbackStatus;

        // Act
        await FailOverAsync(machine);

        // Assert
        Assert.Equal((expectedStops, 1), (_fallback.Stops, _fallback.Starts));
        Assert.Equal(HealthStatus.Running, _fallback.Status); // It was stopped before it was started
    }

    // [B]OUNDARY: A fallback that needs some time to become ready is not a failure
    [Fact]
    public async Task SlowStartingFallback_IsNeitherReportedNorStartedAgain()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(failureThreshold: 3);
        _fallback.StatusAfterStart = HealthStatus.Crashed; // The process runs, but its health check still fails
        await FailOverAsync(machine);

        // Act
        await TickAsync(machine, times: 2);
        _fallback.Status = HealthStatus.Running;
        await TickAsync(machine, times: 5);

        // Assert
        Assert.Empty(_failures);
        Assert.Empty(_recoveries);
        Assert.Equal(1, _fallback.Starts);
    }

    // [B]OUNDARY: A fallback that keeps crashing must not cause a flood of alerts
    [Fact]
    public async Task CrashLoopingFallback_IsReportedOnlyOnce()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(failureThreshold: 3, recoveryThreshold: 2);
        await FailOverAsync(machine);

        // Act: After each start, the fallback passes one check and then crashes again
        for (var i = 0; i < 100; i++)
        {
            var wasRunning = _fallback.Status == HealthStatus.Running;
            await TickAsync(machine);
            if (wasRunning)
                _fallback.Status = HealthStatus.Stopped;
        }

        // Assert
        Assert.Single(_failures);
        Assert.Empty(_recoveries);
        Assert.InRange(_fallback.Starts, 2, 20);
    }

    // [I]NVERSE: A stopped fallback is normal while the main service does the work
    [Fact]
    public async Task StoppedFallback_IsIgnored_WhileMainServiceIsUsed()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(failureThreshold: 3);

        // Act
        await TickAsync(machine, times: 10); // Healthy
        _main.Status = HealthStatus.Crashed;
        await TickAsync(machine, times: 2); // Degraded

        // Assert
        Assert.Equal(PairState.Degraded, machine.CurrentState);
        Assert.Equal(0, _fallback.Starts);
        Assert.Empty(_failures);
    }

    // [I]NVERSE: After a stable phase, a new failure is handled at once, without the long pause from before
    [Fact]
    public async Task StableFallback_IsStartedWithoutPause_WhenItFailsAgain()
    {
        // Arrange: After many failed attempts, the pause has grown to one minute. Then the fallback starts and is stable.
        var machine = await CreateHealthyPairAsync(failureThreshold: 1, recoveryThreshold: 1);
        _fallback.StartError = new Exception("port in use");
        await FailOverAsync(machine);
        await TickAsync(machine, times: 40);
        _fallback.StartError = null;
        for (var i = 0; i < 20 && _fallback.Status != HealthStatus.Running; i++)
            await TickAsync(machine);
        await TickAsync(machine);
        Assert.Single(_recoveries);
        var startsBefore = _fallback.Starts;

        // Act
        _fallback.Status = HealthStatus.Stopped;
        await TickAsync(machine);

        // Assert
        Assert.Equal(startsBefore + 1, _fallback.Starts);
    }

    // [B]OUNDARY: Once the main service is back, a failed fallback is not started again
    [Fact]
    public async Task FailedFallback_IsNotStartedAgain_WhenMainServiceIsBack()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync();
        _fallback.StartError = new Exception("port in use");
        await FailOverAsync(machine);

        // Act: The next start attempt would be due in this check
        _main.Status = HealthStatus.Running;
        await TickAsync(machine);

        // Assert
        Assert.Equal(PairState.Recovering, machine.CurrentState);
        Assert.Equal(1, _fallback.Starts);
    }

    // [C]ROSS-CHECK: Failed checks from an earlier outage do not count in the next one, even if someone has already started the fallback
    [Theory]
    [InlineData(HealthStatus.Stopped)]
    [InlineData(HealthStatus.Running)]
    public async Task NextFailover_DoesNotCountEarlierFallbackFailures(HealthStatus fallbackStatus)
    {
        // Arrange: First outage with two failed checks of the fallback, one below the threshold
        var machine = await CreateHealthyPairAsync(failureThreshold: 3, recoveryThreshold: 1);
        await FailOverAsync(machine);
        _fallback.Status = HealthStatus.Crashed;
        await TickAsync(machine, times: 2);
        _main.Status = HealthStatus.Running;
        await TickAsync(machine, times: 2); // Recovering, then Healthy
        Assert.Equal(PairState.Healthy, machine.CurrentState);

        // Act: Second outage, in which the fallback starts slowly
        (_fallback.Status, _fallback.StatusAfterStart) = (fallbackStatus, HealthStatus.Crashed);
        await FailOverAsync(machine);
        await TickAsync(machine); // Only the first failed check in this outage

        // Assert
        Assert.Empty(_failures);
        Assert.Equal(2, _fallback.Starts); // One start per failover
    }

    // [C]ROSS-CHECK: Being stable in an earlier outage does not allow a restart while the fallback is still starting
    [Fact]
    public async Task NextFailover_DoesNotRestartSlowStartingFallback()
    {
        // Arrange: First outage with a stable fallback
        var machine = await CreateHealthyPairAsync(failureThreshold: 1, recoveryThreshold: 1);
        await FailOverAsync(machine);
        await TickAsync(machine, times: 5);
        _main.Status = HealthStatus.Running;
        await TickAsync(machine, times: 2); // Recovering, then Healthy
        Assert.Equal(PairState.Healthy, machine.CurrentState);
        var stopsInFirstOutage = _fallback.Stops;

        // Act: Second outage, in which the fallback starts slowly
        _fallback.StatusAfterStart = HealthStatus.Crashed;
        await FailOverAsync(machine);
        await TickAsync(machine, times: 10);

        // Assert
        Assert.Equal(stopsInFirstOutage, _fallback.Stops);
    }

    // [C]ROSS-CHECK: A later failover starts with a clean slate and reports a new failure again
    [Fact]
    public async Task NextFailover_ReportsFallbackFailureAgain_AndStartsWithoutPause()
    {
        // Arrange: First outage, in which the fallback could not be started
        var machine = await CreateHealthyPairAsync(failureThreshold: 1, recoveryThreshold: 1);
        _fallback.StartError = new Exception("port in use");
        await FailOverAsync(machine);
        await TickAsync(machine, times: 20); // Several attempts, so the pause has grown
        _main.Status = HealthStatus.Running;
        await TickAsync(machine, times: 2); // Recovering, then Healthy
        Assert.Equal(PairState.Healthy, machine.CurrentState);
        var startsInFirstOutage = _fallback.Starts;

        // Act: Second outage
        await FailOverAsync(machine);
        await TickAsync(machine);

        // Assert
        Assert.Equal(2, _failures.Count);
        Assert.Equal(startsInFirstOutage + 2, _fallback.Starts); // The failover and the immediate retry
    }
}
