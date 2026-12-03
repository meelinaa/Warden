using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;

namespace Warden.Tests.Domain.StateMachine;

/// <summary>
/// After a restart, Warden continues from its last checkpoint. The notifications before and after the restart
/// are recorded together, so the tests notice repeated alerts.
/// </summary>
public class PairStateMachineRestartTests : PairSimulation
{
    private static readonly PairPolicy Policy = new() { FailureThreshold = 3, RecoveryThreshold = 2, RecoveryDelay = TimeSpan.FromSeconds(60) };

    /// <summary>
    /// Replaces the pair, like a restart of Warden that takes 5 minutes.
    /// </summary>
    private PairStateMachine Restart(PairStateMachine machine, PairPolicy? policy = null)
    {
        var checkpoint = machine.Checkpoint;
        _time.Advance(TimeSpan.FromMinutes(5));
        return CreateNewPair(policy ?? Policy, checkpoint);
    }

    // [R]IGHT: The outage goes on. The API still shows when it began. The admin already knows about it, and the services stay as they are.
    [Fact]
    public async Task Restart_ContinuesOutage_WithoutAnotherAlert()
    {
        // Arrange
        var policy = Policy with { AutomaticRecovery = false };
        var machine = await CreateHealthyPairAsync(policy);
        await FailOverAsync(machine);
        var outageBeganAt = machine.Snapshot.StateChangedAt;

        // Act
        machine = Restart(machine, policy);
        var atFirst = (machine.CurrentState, machine.Snapshot.StateChangedAt);
        await TickAsync(machine, times: 100);

        // Assert
        Assert.Equal((PairState.FallbackActive, outageBeganAt), atFirst);
        Assert.Equal((PairState.FallbackActive, outageBeganAt), (machine.CurrentState, machine.Snapshot.StateChangedAt));
        Assert.Single(_crashes);
        Assert.Empty(_failures);
        Assert.Equal((1, 1), (_main.Stops, _fallback.Starts)); // Only the failover itself
    }

    // [R]IGHT: The admin learns that the outage is over, although Warden was restarted in the meantime
    [Fact]
    public async Task Restart_ReportsEndOfEarlierOutage()
    {
        // Arrange: Someone repairs the main service while Warden is restarted
        var machine = await CreateHealthyPairAsync(Policy);
        await FailOverAsync(machine);
        _main.Status = HealthStatus.Running;

        // Act
        machine = Restart(machine);
        await TickUntilAsync(machine, PairState.Healthy);

        // Assert
        Assert.Single(_mainRecoveries);
        Assert.Equal((HealthStatus.Running, HealthStatus.Stopped), (_main.Status, _fallback.Status));
    }

    // [B]OUNDARY: Like after a failover, Warden waits before it tries to start the main service
    [Fact]
    public async Task Restart_StartsMainService_ExactlyAfterRecoveryDelay()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        await FailOverAsync(machine);

        // Act
        machine = Restart(machine);
        var restartedAt = Elapsed.TotalSeconds;
        var starts = await RecordStartsAsync(machine, _main, untilSecond: restartedAt + 100);

        // Assert
        Assert.Equal(restartedAt + 60, starts.First());
    }

    // [E]RROR: After a restart of the server, the fallback may not be running any more. This is a new problem,
    // so Warden starts it after the usual number of checks and informs the admin.
    [Fact]
    public async Task Restart_StartsFallback_WhenItIsNotRunningAnyMore()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        await FailOverAsync(machine);
        _fallback.Status = HealthStatus.Stopped;

        // Act & Assert
        machine = Restart(machine);
        await TickAsync(machine, times: 2);
        Assert.Equal((1, 0), (_fallback.Starts, _failures.Count));

        await TickAsync(machine);
        Assert.Equal((2, HealthStatus.Running), (_fallback.Starts, _fallback.Status));
        Assert.Single(_failures);
        Assert.Single(_crashes);
    }

    // [B]OUNDARY: If Warden ended in the middle of a recovery, the main service has to prove again that it is stable
    [Theory]
    [InlineData(false, PairState.FallbackActive)]
    [InlineData(true, PairState.MainDown)]
    public async Task Restart_RepeatsRecovery_IfItWasNotCompleted(bool hasNoFallback, PairState expected)
    {
        // Arrange
        (_fallback.IsNone, _fallback.IsObserveOnly) = (hasNoFallback, hasNoFallback);
        var machine = await CreateHealthyPairAsync(Policy);
        _main.Status = HealthStatus.Crashed;
        await TickUntilAsync(machine, PairState.Recovering);

        // Act
        machine = Restart(machine);
        var atFirst = (machine.CurrentState, machine.Snapshot.StateChangedAt);
        var restartedAt = _time.GetUtcNow();
        _main.Status = HealthStatus.Running;
        await TickUntilAsync(machine, PairState.Healthy);

        // Assert
        Assert.Equal((expected, restartedAt), atFirst);
        Assert.Equal((1, 1), (_crashes.Count, _mainRecoveries.Count));
        Assert.Empty(_failedRecoveries);
    }

    // [B]OUNDARY: The settings may have changed during the restart
    [Fact]
    public async Task Restart_ContinuesOutage_WithoutTheFallbackThatWasRemoved()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        await FailOverAsync(machine);
        (_fallback.IsNone, _fallback.IsObserveOnly) = (true, true);

        // Act
        machine = Restart(machine);
        await TickAsync(machine);

        // Assert
        Assert.Equal(PairState.MainDown, machine.CurrentState);
        Assert.Single(_crashes);
    }

    // [I]NVERSE: Without an outage or a maintenance, the first checks decide. An earlier failed check does not count any more.
    [Theory]
    [InlineData(PairState.Startup)]
    [InlineData(PairState.Healthy)]
    [InlineData(PairState.Degraded)]
    public async Task Restart_BeginsFromTheStart_WithoutOutage(PairState state)
    {
        // Arrange
        var checkpoint = new PairCheckpoint(state, _time.GetUtcNow() - TimeSpan.FromMinutes(5));
        _main.Status = HealthStatus.Crashed;

        // Act & Assert
        var machine = CreateNewPair(Policy, checkpoint);
        Assert.Equal((PairState.Startup, _time.GetUtcNow()), (machine.CurrentState, machine.Snapshot.StateChangedAt));

        await TickAsync(machine, times: 2);
        Assert.Equal(PairState.Degraded, machine.CurrentState);

        await TickAsync(machine);
        Assert.Equal(PairState.FallbackActive, machine.CurrentState);
        Assert.Single(_crashes);
    }

    // [R]IGHT: The maintenance goes on, and the admin already knows about it. The reminders still come after every full day.
    [Fact]
    public async Task Restart_ContinuesMaintenance_WithoutAnotherAlert()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        await machine.SetMaintenanceAsync(true);
        var beganAt = _time.GetUtcNow();

        async Task<int> CountAlertsAsync(double hour, bool isActive = true)
        {
            _maintenanceChanges.Clear();
            _time.SetUtcNow(beganAt + TimeSpan.FromHours(hour));
            await machine.SetMaintenanceAsync(isActive);
            await machine.TickAsync(CancellationToken.None);
            return _maintenanceChanges.Count;
        }

        // Act & Assert: Both restarts take 5 minutes
        _time.SetUtcNow(beganAt + TimeSpan.FromHours(20));
        machine = Restart(machine);
        Assert.Equal((PairState.Maintenance, beganAt), (machine.CurrentState, machine.Snapshot.StateChangedAt));
        Assert.Equal(0, await CountAlertsAsync(23.9));
        Assert.Equal(1, await CountAlertsAsync(24));

        machine = Restart(machine);
        Assert.Equal(0, await CountAlertsAsync(47.9));
        Assert.Equal(1, await CountAlertsAsync(48));

        Assert.Equal(1, await CountAlertsAsync(49, isActive: false));
        Assert.Equal(PairState.Healthy, machine.CurrentState); // The check has already been successful.
    }

    // [B]OUNDARY: After a long time without any check, for example because the computer was asleep, there is only one reminder
    [Fact]
    public async Task Maintenance_IsOnlyReportedOnce_AfterSeveralDaysWithoutChecks()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        await machine.SetMaintenanceAsync(true);
        _maintenanceChanges.Clear();

        // Act
        _time.Advance(TimeSpan.FromHours(24 * 5 + 1));
        await TickAsync(machine, times: 10);

        // Assert
        Assert.Equal(["TestPair has been in maintenance mode for 121 hours. There is still no failover."], _maintenanceChanges);
    }

    // [B]OUNDARY: If the clock was set back, the maintenance seems to begin in the future. This must not lead to a reminder.
    [Fact]
    public async Task Maintenance_IsNotReported_WhenTheClockWasSetBack()
    {
        // Arrange
        var checkpoint = new PairCheckpoint(PairState.Maintenance, _time.GetUtcNow() + TimeSpan.FromHours(30));
        var machine = CreateNewPair(Policy, checkpoint);

        // Act
        await TickAsync(machine);
        _time.Advance(TimeSpan.FromHours(31));
        await TickAsync(machine);

        // Assert
        Assert.Empty(_maintenanceChanges);
    }

    // [C]ROSS-CHECK: A failed recovery is only reported once in an outage, even if Warden is restarted
    [Fact]
    public async Task Restart_DoesNotReportFailedRecoveryAgain()
    {
        // Arrange
        _main.StatusAfterStart = HealthStatus.Crashed;
        var machine = await CreateHealthyPairAsync(Policy);
        await FailOverAsync(machine);
        await TickUntilAsync(machine, PairState.Recovering);
        await TickUntilAsync(machine, PairState.FallbackActive);

        // Act
        machine = Restart(machine);
        await TickUntilAsync(machine, PairState.Recovering);
        await TickUntilAsync(machine, PairState.FallbackActive);

        // Assert
        Assert.Single(_failedRecoveries);
    }

    // [C]ROSS-CHECK: The admin already knows that the fallback has failed, but not that it works again.
    // Without a working fallback, the main service is urgent, so the pauses before its starts stay short.
    [Fact]
    public async Task Restart_OnlyReportsChangesOfTheFallback()
    {
        // Arrange
        _main.StatusAfterStart = HealthStatus.Crashed;
        _fallback.StartError = new Exception("port in use");
        var machine = await CreateHealthyPairAsync(Policy);
        await FailOverAsync(machine);

        // Act
        machine = Restart(machine);
        var restartedAt = Elapsed.TotalSeconds;
        var starts = await RecordStartsAsync(machine, _main, untilSecond: restartedAt + 50);
        var failures = _failures.Count;
        _fallback.StartError = null;
        await TickAsync(machine, times: 20);

        // Assert
        Assert.Equal(restartedAt + 5, starts.First());
        Assert.Equal((1, 1), (failures, _failures.Count));
        Assert.Single(_recoveries);
    }

    // [C]ROSS-CHECK: The same applies to a fallback that cannot be stopped although the main service is healthy
    [Fact]
    public async Task Restart_OnlyReportsThatFallbackHasBeenStopped()
    {
        // Arrange
        (_fallback.Status, _fallback.StopError) = (HealthStatus.Running, new Exception("access denied"));
        var machine = await CreateHealthyPairAsync(Policy);
        await TickAsync(machine, times: 10);

        // Act
        machine = Restart(machine);
        await TickAsync(machine, times: 10);
        var failedStops = _failedFallbackStops.Count;
        _fallback.StopError = null;
        await TickAsync(machine, times: 20);

        // Assert
        Assert.Equal((1, 1), (failedStops, _failedFallbackStops.Count));
        Assert.Single(_fallbackStops);
    }

    // [C]ROSS-CHECK: A second restart right after the first one changes nothing
    [Theory]
    [InlineData(PairState.FallbackActive, true, false, false)]
    [InlineData(PairState.FallbackActive, false, true, true)]
    [InlineData(PairState.Maintenance, false, false, false)]
    public void Checkpoint_IsTheSame_AfterRestart(PairState state, bool recoveryFailed, bool fallbackFailed, bool stopFailed)
    {
        // Arrange
        var checkpoint = new PairCheckpoint(state, _time.GetUtcNow() - TimeSpan.FromHours(3))
        {
            IsRecoveryFailureReported = recoveryFailed,
            IsFallbackFailureReported = fallbackFailed,
            IsFallbackStopFailureReported = stopFailed
        };

        // Act
        var machine = CreateNewPair(Policy, checkpoint);

        // Assert
        Assert.Equal(checkpoint, machine.Checkpoint);
    }
}
