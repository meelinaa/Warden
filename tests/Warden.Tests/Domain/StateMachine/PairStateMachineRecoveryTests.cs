using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;

namespace Warden.Tests.Domain.StateMachine;

/// <summary>
/// Tests how a pair returns to the main service after a failover.
/// </summary>
public class PairStateMachineRecoveryTests : PairSimulation
{
    private static readonly PairPolicy Policy = new() { FailureThreshold = 3, RecoveryThreshold = 2, RecoveryDelay = TimeSpan.FromSeconds(60) };

    /// <summary>
    /// The first failed check already leads to a failover and, after a start by Warden, to an aborted recovery.
    /// </summary>
    private static readonly PairPolicy StrictPolicy = Policy with { FailureThreshold = 1 };

    // [R]IGHT: Warden starts the main service again. The fallback keeps running until the main service is stable.
    [Fact]
    public async Task MainService_IsStartedAgain_AndReplacesFallback()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        await FailOverAsync(machine);

        // Act
        await TickUntilAsync(machine, PairState.Recovering);
        await TickAsync(machine); // First successful check
        var belowThreshold = (machine.CurrentState, _fallback.Status);
        await TickAsync(machine);

        // Assert
        Assert.Equal((PairState.Recovering, HealthStatus.Running), belowThreshold);
        Assert.Equal(PairState.Healthy, machine.CurrentState);
        Assert.Equal((HealthStatus.Running, HealthStatus.Stopped), (_main.Status, _fallback.Status));
        Assert.Equal((1, 1), (_main.Starts, _fallback.Starts));
        Assert.EndsWith("Warden keeps trying to start the main service again, with growing pauses.", Assert.Single(_crashes));
        Assert.Single(_mainRecoveries);
        Assert.Empty(_failedRecoveries);
        Assert.Empty(_failedOperations);
    }

    // [B]OUNDARY: Services that depend on the main service are only started once it is stable, and only once
    [Fact]
    public async Task DependentsOfMainService_AreStarted_OnceItIsStable()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        await FailOverAsync(machine);
        await TickUntilAsync(machine, PairState.Recovering);

        // Act
        await TickAsync(machine); // First successful check
        var startsBelowThreshold = _main.DependentStarts;
        await TickAsync(machine);
        var startsAtThreshold = _main.DependentStarts;
        await TickAsync(machine, times: 20);

        // Assert
        Assert.Equal((0, 1), (startsBelowThreshold, startsAtThreshold));
        Assert.Equal(1, _main.DependentStarts);
        Assert.EndsWith("has recovered.", Assert.Single(_mainRecoveries));
    }

    // [I]NVERSE: After a failed recovery, they would only be stopped again
    [Fact]
    public async Task DependentsOfMainService_AreNotStarted_WhenRecoveryFails()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        _main.StatusAfterStart = HealthStatus.Crashed;
        await FailOverAsync(machine);

        // Act
        await TickUntilAsync(machine, PairState.Recovering);
        await TickUntilAsync(machine, PairState.FallbackActive);

        // Assert
        Assert.Equal(0, _main.DependentStarts);
    }

    // [E]RROR: The admin learns which dependent services could not be started. The recovery itself was successful.
    [Fact]
    public async Task FailedStartOfDependents_IsReportedWithTheRecovery()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        _main.DependentsError = new Exception("These services could not be started: Reports");

        // Act
        await FailOverAsync(machine);
        await TickUntilAsync(machine, PairState.Healthy);

        // Assert
        Assert.Equal("The main service for TestPair has recovered. These services could not be started: Reports", Assert.Single(_mainRecoveries));
        Assert.Contains("Failed to start dependents of main target for 'TestPair'", Assert.Single(_failedOperations));
        Assert.Equal(HealthStatus.Stopped, _fallback.Status);
    }

    // [B]OUNDARY: The first attempt is made with the first check after the configured delay. The failover happens after 10 seconds.
    [Theory]
    [InlineData(1, 15)]
    [InlineData(30, 40)]
    [InlineData(60, 70)]
    public async Task FirstAttempt_IsMadeAfterRecoveryDelay(int delaySeconds, double expectedStart)
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy with { RecoveryDelay = TimeSpan.FromSeconds(delaySeconds) });
        _main.Status = HealthStatus.Crashed;

        // Act
        var starts = await RecordStartsAsync(machine, _main, untilSecond: 300);

        // Assert
        Assert.Equal([expectedStart], starts);
        Assert.Equal(PairState.Healthy, machine.CurrentState);
    }

    // [B]OUNDARY: The pauses between failed attempts grow up to 30 minutes. They start when an attempt has failed, 5 seconds after its start.
    [Fact]
    public async Task FailedAttempts_AreRepeatedWithGrowingPauses_ButReportedOnce()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(StrictPolicy);
        _main.Status = HealthStatus.Crashed;
        _main.StatusAfterStart = HealthStatus.Crashed;

        // Act
        var starts = await RecordStartsAsync(machine, _main, untilSecond: 5495);

        // Assert
        Assert.Equal([60, 185, 430, 915, 1880, 3685, 5490], starts);
        Assert.Contains("failed. It is not healthy (status: Crashed).", Assert.Single(_failedRecoveries));
        Assert.EndsWith("Further failed attempts are only logged.", _failedRecoveries[0]);
        Assert.Single(_crashes);
        Assert.Equal(7, _failedOperations.Count); // Every failed attempt is logged
        Assert.Equal((HealthStatus.Stopped, HealthStatus.Running), (_main.Status, _fallback.Status));
        Assert.Equal(0, _fallback.Stops);
    }

    // [E]RROR: If the main service cannot be started, the admin learns why
    [Fact]
    public async Task FailedStart_IsReportedWithReason()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        _main.StartError = new Exception("service is disabled");

        // Act
        await FailOverAsync(machine);
        await TickUntilAsync(machine, PairState.Recovering);
        await TickUntilAsync(machine, PairState.FallbackActive);

        // Assert
        Assert.Contains("It could not be started (service is disabled).", Assert.Single(_failedRecoveries));
        Assert.Contains(_failedOperations, m => m.Contains("Failed to start main target for 'TestPair': service is disabled"));
        Assert.Equal(HealthStatus.Running, _fallback.Status);
    }

    // [C]ROSS-CHECK: If the main service was healthy in the meantime, an earlier error from its start is not the reason
    [Fact]
    public async Task StartError_IsNotReported_AfterSuccessfulCheck()
    {
        // Arrange: The start is reported as failed, but the main service is running, for example because it only started slowly
        var machine = await CreateHealthyPairAsync(Policy);
        _main.StartError = new Exception("no answer within 30 seconds");
        await FailOverAsync(machine);
        await TickUntilAsync(machine, PairState.Recovering);
        _main.Status = HealthStatus.Running;
        await TickAsync(machine);

        // Act
        _main.Status = HealthStatus.Stopped;
        await TickAsync(machine);

        // Assert
        Assert.Equal(PairState.FallbackActive, machine.CurrentState);
        Assert.Contains("It is not healthy (status: Stopped).", Assert.Single(_failedRecoveries));
    }

    // [B]OUNDARY: A main service that Warden has started may need some time to become healthy, but not forever
    [Theory]
    [InlineData(HealthStatus.Crashed, 2, PairState.Recovering)] // The process runs, but its health check still fails.
    [InlineData(HealthStatus.Crashed, 3, PairState.FallbackActive)]
    [InlineData(HealthStatus.Stopped, 2, PairState.Recovering)] // The process has not been started yet.
    [InlineData(HealthStatus.Stopped, 3, PairState.FallbackActive)]
    public async Task StartedMainService_HasTimeUntilFailureThreshold(HealthStatus statusAfterStart, int failedChecks, PairState expectedState)
    {
        // Arrange: The main service was healthy before the outage. This must not shorten its time to start.
        var machine = await CreateHealthyPairAsync(Policy);
        await TickAsync(machine, times: 3);
        _main.StatusAfterStart = statusAfterStart;
        await FailOverAsync(machine);
        await TickUntilAsync(machine, PairState.Recovering);

        // Act
        await TickAsync(machine, failedChecks);

        // Assert
        Assert.Equal(expectedState, machine.CurrentState);
    }

    // [R]IGHT: A main service that starts slowly replaces the fallback as well
    [Fact]
    public async Task SlowStartingMainService_ReplacesFallback()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        _main.StatusAfterStart = HealthStatus.StartPending;
        await FailOverAsync(machine);
        await TickUntilAsync(machine, PairState.Recovering);

        // Act
        await TickAsync(machine, times: 11); // Starting for 55 seconds
        _main.Status = HealthStatus.Crashed;
        await TickAsync(machine, times: 2); // Running, but not healthy yet
        _main.Status = HealthStatus.Running;
        await TickAsync(machine, times: 2);

        // Assert
        Assert.Equal(PairState.Healthy, machine.CurrentState);
        Assert.Equal(1, _main.Starts);
        Assert.Empty(_failedRecoveries);
    }

    // [B]OUNDARY: The time that the main service hung before its restart must not shorten its time to start
    [Fact]
    public async Task HungMainService_HasFullTimeToStart_AfterRestart()
    {
        // Arrange: The main service hangs while stopping, does not react to the stop and starts slowly
        var machine = await CreateHealthyPairAsync(StrictPolicy);
        _main.Status = HealthStatus.StopPending;
        _main.StopError = new Exception("no reaction");
        _main.StatusAfterStart = HealthStatus.StartPending;
        await TickUntilAsync(machine, PairState.Recovering);

        // Act
        await TickAsync(machine, times: 12); // Checks from 0 to 55 seconds after the start
        var stateBeforeTimeout = machine.CurrentState;
        await TickAsync(machine); // At 60 seconds

        // Assert
        Assert.Equal(PairState.Recovering, stateBeforeTimeout);
        Assert.Equal(PairState.FallbackActive, machine.CurrentState);
    }

    // [I]NVERSE: After the first successful check, a single failed check is enough to go back, as the fallback is still running
    [Fact]
    public async Task MainService_FailingAfterFirstSuccess_IsStoppedAtOnce()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        await FailOverAsync(machine);
        await TickUntilAsync(machine, PairState.Recovering);
        await TickAsync(machine); // First successful check

        // Act
        _main.Status = HealthStatus.Crashed;
        await TickAsync(machine);

        // Assert
        Assert.Equal(PairState.FallbackActive, machine.CurrentState);
        Assert.Equal((HealthStatus.Stopped, HealthStatus.Running), (_main.Status, _fallback.Status));
        Assert.Equal(0, _fallback.Stops);
        Assert.Single(_failedRecoveries);
        Assert.Single(_crashes); // This is a failed recovery, not another crash
    }

    // [E]RROR: Starting a main service that is still running but hangs would have no effect, so it is stopped first
    [Fact]
    public async Task HangingMainService_IsStoppedBeforeItIsStarted()
    {
        // Arrange: The main service could not be stopped during the failover
        var machine = await CreateHealthyPairAsync(Policy);
        _main.StopError = new Exception("access denied");
        await FailOverAsync(machine);
        _main.StopError = null;
        var stopsBefore = _main.Stops;

        // Act
        await TickUntilAsync(machine, PairState.Recovering);

        // Assert
        Assert.Equal((stopsBefore + 1, 1), (_main.Stops, _main.Starts));
        Assert.Equal(HealthStatus.Running, _main.Status); // It was stopped before it was started
    }

    // [E]RROR: If no fallback is running, Warden tries to start the main service much sooner and more often
    [Fact]
    public async Task MainService_IsStartedSoon_WhenFallbackCannotBeStarted()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(StrictPolicy);
        _main.Status = HealthStatus.Crashed;
        _main.StatusAfterStart = HealthStatus.Crashed;
        _fallback.StartError = new Exception("port in use");

        // Act
        var starts = await RecordStartsAsync(machine, _main, untilSecond: 220);

        // Assert
        Assert.Equal([5, 20, 45, 90, 155, 220], starts);
        Assert.Single(_failedRecoveries);
        Assert.Single(_failures);
        Assert.InRange(_fallback.Starts, 5, 8); // Warden also keeps trying to start the fallback, with growing pauses
    }

    // [E]RROR: The same applies if the fallback fails later
    [Fact]
    public async Task MainService_IsStartedSoon_WhenFallbackFailsLater()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(StrictPolicy);
        await FailOverAsync(machine);
        await TickAsync(machine, times: 5); // Until 30 seconds

        // Act
        _fallback.StartError = new Exception("port in use");
        _fallback.Status = HealthStatus.Stopped;
        var starts = await RecordStartsAsync(machine, _main, untilSecond: 100);

        // Assert
        Assert.Equal([35], starts); // The fallback has failed at 30 seconds
        Assert.Equal(PairState.Healthy, machine.CurrentState);
    }

    // [R]IGHT: Without a fallback ("None"), Warden simply restarts the main service
    [Fact]
    public async Task MainServiceWithoutFallback_IsRestarted()
    {
        // Arrange
        _fallback.IsObserveOnly = true;
        _fallback.Status = HealthStatus.Running; // Like NoOpMonitor
        var machine = await CreateHealthyPairAsync(StrictPolicy);
        _main.Status = HealthStatus.Crashed;

        // Act
        var starts = await RecordStartsAsync(machine, _main, untilSecond: 100);

        // Assert
        Assert.Equal([5], starts);
        Assert.Equal(PairState.Healthy, machine.CurrentState);
        Assert.Contains("There is no fallback that Warden can start.", Assert.Single(_crashes));
    }

    // [I]NVERSE: Warden cannot start a main service that it can only check ("Ping"), but returns to it once it is available
    [Fact]
    public async Task ObserveOnlyMainService_IsNeverStarted()
    {
        // Arrange
        _main.IsObserveOnly = true;
        var machine = await CreateHealthyPairAsync(Policy);
        await FailOverAsync(machine);

        // Act
        await TickAsync(machine, times: 1000);
        var stateDuringOutage = machine.CurrentState;
        _main.Status = HealthStatus.Running;
        await TickAsync(machine, times: 3);

        // Assert
        Assert.Equal(PairState.FallbackActive, stateDuringOutage);
        Assert.Equal(PairState.Healthy, machine.CurrentState);
        Assert.Equal(0, _main.Starts);
        Assert.Contains("Warden cannot start the main service", Assert.Single(_crashes));
        Assert.Empty(_failedRecoveries);
    }

    // [I]NVERSE: If automatic recovery is turned off, Warden never starts the main service, not even if the fallback fails.
    // It still notices when someone has started it by hand.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutAutomaticRecovery_MainServiceHasToBeStartedByHand(bool fallbackWorks)
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy with { AutomaticRecovery = false });
        _fallback.StartError = fallbackWorks ? null : new Exception("port in use");
        await FailOverAsync(machine);

        // Act
        await TickAsync(machine, times: 1000); // More than an hour
        var startsByWarden = _main.Starts;
        _main.Status = HealthStatus.Running;
        await TickAsync(machine, times: 3);

        // Assert
        Assert.Equal(0, startsByWarden);
        Assert.Equal(PairState.Healthy, machine.CurrentState);
        Assert.Equal((HealthStatus.Running, HealthStatus.Stopped), (_main.Status, _fallback.Status));
        Assert.Contains("start the main service by hand", Assert.Single(_crashes));
    }

    // [C]ROSS-CHECK: A main service that keeps crashing after each recovery gets longer and longer pauses.
    // They only start from the beginning after 30 healthy minutes.
    [Theory]
    [InlineData(1, 120)]
    [InlineData(29, 120)]
    [InlineData(30, 60)]
    public async Task NextOutage_HasLongerPause_UnlessPairWasHealthyForLong(int healthyMinutes, int expectedPauseSeconds)
    {
        // Arrange: First outage, in which the first attempt works
        var machine = await CreateHealthyPairAsync(StrictPolicy);
        await FailOverAsync(machine);
        await TickUntilAsync(machine, PairState.Healthy);
        _time.Advance(TimeSpan.FromMinutes(healthyMinutes));

        // Act: Second outage
        var failoverSecond = Elapsed.TotalSeconds;
        _main.Status = HealthStatus.Crashed;
        var starts = await RecordStartsAsync(machine, _main, untilSecond: failoverSecond + 200);

        // Assert
        Assert.Equal([failoverSecond + expectedPauseSeconds], starts);
    }

    // [C]ROSS-CHECK: A failed recovery is reported again in the next outage
    [Fact]
    public async Task NextOutage_ReportsFailedRecoveryAgain()
    {
        // Arrange: First outage with a failed and a successful attempt
        var machine = await CreateHealthyPairAsync(StrictPolicy);
        _main.StatusAfterStart = HealthStatus.Crashed;
        await FailOverAsync(machine);
        await TickUntilAsync(machine, PairState.Recovering);
        await TickUntilAsync(machine, PairState.FallbackActive);
        _main.StatusAfterStart = HealthStatus.Running;
        await TickUntilAsync(machine, PairState.Healthy);

        // Act: Second outage with a failed attempt
        _main.StatusAfterStart = HealthStatus.Crashed;
        await FailOverAsync(machine);
        await TickUntilAsync(machine, PairState.Recovering);
        await TickUntilAsync(machine, PairState.FallbackActive);

        // Assert
        Assert.Equal(2, _failedRecoveries.Count);
    }

    // [E]RROR: Whoever starts the main service by hand wants to know if it fails again, every time.
    // As Warden has not started it, a single failed check is enough.
    [Fact]
    public async Task FailedManualRecovery_IsReportedEveryTime()
    {
        // Arrange: Warden has already reported that its own attempt failed
        var machine = await CreateHealthyPairAsync(Policy);
        _main.StatusAfterStart = HealthStatus.Crashed;
        await FailOverAsync(machine);
        await TickUntilAsync(machine, PairState.Recovering);
        await TickUntilAsync(machine, PairState.FallbackActive);
        var reportsBefore = _failedRecoveries.Count;

        for (var i = 1; i <= 2; i++)
        {
            // Act
            _main.Status = HealthStatus.Running;
            await TickAsync(machine);
            var stateAfterStart = machine.CurrentState;
            _main.Status = HealthStatus.Crashed;
            await TickAsync(machine);

            // Assert
            Assert.Equal(PairState.Recovering, stateAfterStart);
            Assert.Equal(PairState.FallbackActive, machine.CurrentState);
            Assert.Equal(reportsBefore + i, _failedRecoveries.Count);
            Assert.DoesNotContain("only logged", _failedRecoveries[^1]);
        }
    }

    // [I]NVERSE: While someone switches back by hand, Warden must not start the fallback again
    [Theory]
    [InlineData(HealthStatus.StartPending)]
    [InlineData(HealthStatus.ContinuePending)]
    public async Task ManualSwitch_IsNotDisturbed(HealthStatus pendingStatus)
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(StrictPolicy with { AutomaticRecovery = false });
        await FailOverAsync(machine);
        await TickAsync(machine, times: 5);

        // Act: Someone stops the fallback and starts the main service
        _fallback.Status = HealthStatus.Stopped;
        _main.Status = pendingStatus;
        await TickAsync(machine, times: 5);
        _main.Status = HealthStatus.Running;
        await TickAsync(machine, times: 3);

        // Assert
        Assert.Equal(PairState.Healthy, machine.CurrentState);
        Assert.Equal(1, _fallback.Starts);
        Assert.Empty(_failures);
    }

    // [B]OUNDARY: If the main service is not coming back, the fallback is needed, so it is supervised
    [Theory]
    [InlineData(HealthStatus.StopPending, 1)] // It is stopping
    [InlineData(HealthStatus.PausePending, 1)]
    [InlineData(HealthStatus.StartPending, 13)] // It hangs for 60 seconds
    public async Task Fallback_IsSupervised_WhileMainServiceIsNotComingBack(HealthStatus mainStatus, int checksUntilStart)
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(StrictPolicy with { AutomaticRecovery = false });
        await FailOverAsync(machine);
        await TickAsync(machine, times: 5);

        // Act
        _fallback.Status = HealthStatus.Stopped;
        _main.Status = mainStatus;
        await TickAsync(machine, checksUntilStart - 1);
        var startsBefore = _fallback.Starts;
        await TickAsync(machine);

        // Assert
        Assert.Equal((1, 2), (startsBefore, _fallback.Starts));
    }

    // [E]RROR: The fallback is also supervised while the main service is not healthy in Recovering
    [Fact]
    public async Task Fallback_IsSupervised_DuringRecovery()
    {
        // Arrange: The fallback cannot be started, so Warden soon tries the main service
        var machine = await CreateHealthyPairAsync(Policy);
        _main.StatusAfterStart = HealthStatus.Crashed;
        _fallback.StartError = new Exception("port in use");
        await FailOverAsync(machine);
        await TickUntilAsync(machine, PairState.Recovering);

        // Act
        _fallback.StartError = null;
        await TickAsync(machine);

        // Assert
        Assert.Equal(PairState.Recovering, machine.CurrentState);
        Assert.Equal(HealthStatus.Running, _fallback.Status);
    }

    // [E]RROR: If the main service fails after a manual switch, the fallback has to be started again
    [Fact]
    public async Task AbortedRecovery_StartsFallback_IfSomeoneHasStoppedIt()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy with { AutomaticRecovery = false });
        await FailOverAsync(machine);
        await TickAsync(machine, times: 5);
        _fallback.Status = HealthStatus.Stopped;
        _main.Status = HealthStatus.Running;
        await TickAsync(machine);

        // Act
        _main.Status = HealthStatus.Crashed;
        await TickAsync(machine);

        // Assert
        Assert.Equal(PairState.FallbackActive, machine.CurrentState);
        Assert.Equal((HealthStatus.Stopped, HealthStatus.Running), (_main.Status, _fallback.Status));
        Assert.Empty(_failures);
    }

    // [E]RROR: If the fallback cannot be started then, this is reported, because no service is running
    [Fact]
    public async Task AbortedRecovery_ReportsFallback_IfItCannotBeStarted()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy with { AutomaticRecovery = false });
        await FailOverAsync(machine);
        await TickAsync(machine, times: 5);
        _fallback.Status = HealthStatus.Stopped;
        _fallback.StartError = new Exception("port in use");
        _main.Status = HealthStatus.Running;
        await TickAsync(machine);

        // Act
        _main.Status = HealthStatus.Crashed;
        await TickAsync(machine);

        // Assert
        Assert.Single(_failedRecoveries);
        Assert.Contains("could not be started (port in use)", Assert.Single(_failures));
    }

    // [B]OUNDARY: After an aborted recovery, a fallback that was started again has the usual time to become ready
    [Fact]
    public async Task AbortedRecovery_DoesNotCountEarlierFallbackFailures()
    {
        // Arrange: Two failed checks of the fallback, one below the threshold, then someone switches back by hand
        var machine = await CreateHealthyPairAsync(Policy with { AutomaticRecovery = false });
        await FailOverAsync(machine);
        _fallback.Status = HealthStatus.Stopped;
        await TickAsync(machine, times: 2);
        _main.Status = HealthStatus.Running;
        await TickAsync(machine);

        // Act: The main service fails again, and the fallback starts slowly
        _fallback.StatusAfterStart = HealthStatus.Crashed;
        _main.Status = HealthStatus.Crashed;
        await TickAsync(machine, times: 3); // Abort, then two failed checks of the fallback

        // Assert
        Assert.Empty(_failures);
    }

    // [C]ROSS-CHECK: A failed recovery neither reports a failed fallback again nor ignores the pauses between its starts
    [Fact]
    public async Task AbortedRecovery_LeavesFailedFallbackToSupervision()
    {
        // Arrange: The fallback has failed, and the pause between its starts has grown
        var machine = await CreateHealthyPairAsync(StrictPolicy with { AutomaticRecovery = false });
        _fallback.StartError = new Exception("port in use");
        await FailOverAsync(machine);
        await TickAsync(machine, times: 16); // The last start was made at 80 seconds, the next one is due at 140 seconds
        var startsBefore = _fallback.Starts;

        // Act: Someone starts the main service by hand, but it fails again
        _main.Status = HealthStatus.Running;
        await TickAsync(machine);
        _main.Status = HealthStatus.Crashed;
        await TickAsync(machine);

        // Assert
        Assert.Equal(PairState.FallbackActive, machine.CurrentState);
        Assert.Equal(startsBefore, _fallback.Starts);
        Assert.Single(_failures);
        Assert.Single(_failedRecoveries);
    }

    // [E]RROR: A fallback that Warden can only check ("Ping") is reported as well, but without promising to start it
    [Fact]
    public async Task ObserveOnlyFallback_IsReportedWithoutPromisingAStart()
    {
        // Arrange
        _fallback.IsObserveOnly = true;
        var machine = await CreateHealthyPairAsync(StrictPolicy with { AutomaticRecovery = false });
        await FailOverAsync(machine);

        // Act
        _fallback.Status = HealthStatus.Crashed;
        await TickAsync(machine, times: 5);

        // Assert
        var message = Assert.Single(_failures);
        Assert.Contains("Warden can only check the fallback, not start it", message);
        Assert.DoesNotContain("keeps trying", message);
    }
}
