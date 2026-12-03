using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;
using Warden.Tests.TestDoubles;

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
    private PairStateMachine Restart(PairStateMachine machine, PairPolicy? policy = null, string targets = "")
    {
        var checkpoint = machine.Checkpoint;
        _time.Advance(TimeSpan.FromMinutes(5));
        return CreateNewPair(policy ?? Policy, checkpoint, targets);
    }

    // [R]IGHT: The outage goes on. The API still shows when it began, and the admin already knows about it.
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
        Assert.Equal((HealthStatus.Stopped, HealthStatus.Running), (_main.Status, _fallback.Status));
    }

    // [E]RROR: If the server was restarted as well, the broken main service may be running, and the fallback may be stopped or broken.
    // Warden repeats the failover after the usual number of checks, but only once. The admin already knows about the outage.
    [Theory]
    [InlineData(HealthStatus.Running, 0)]
    [InlineData(HealthStatus.Stopped, 0)]
    [InlineData(HealthStatus.Crashed, 1)] // Needs a fresh start
    public async Task Restart_RepeatsFailover_ExactlyAfterFailureThreshold(HealthStatus fallbackStatus, int expectedFallbackStops)
    {
        // Arrange
        var policy = Policy with { AutomaticRecovery = false };
        var machine = await CreateHealthyPairAsync(policy);
        await FailOverAsync(machine);
        (_main.Status, _fallback.Status) = (HealthStatus.Crashed, fallbackStatus);

        // Act & Assert
        machine = Restart(machine, policy);
        await TickAsync(machine, times: 2);
        Assert.Equal((1, 0, 1), (_main.Stops, _fallback.Stops, _fallback.Starts)); // Only the failover before the restart

        await TickAsync(machine);
        Assert.Equal((2, expectedFallbackStops, 2), (_main.Stops, _fallback.Stops, _fallback.Starts));
        Assert.Equal((HealthStatus.Stopped, HealthStatus.Running), (_main.Status, _fallback.Status));
        Assert.Equal(["After the restart, the main service failed 3 checks in a row (status: Crashed). Warden has repeated the failover."], _repeatedFailovers);

        _main.Status = HealthStatus.Crashed; // Someone has started it by hand, so it must not be stopped again.
        await TickAsync(machine, times: 100);
        Assert.Equal((2, expectedFallbackStops, 2), (_main.Stops, _fallback.Stops, _fallback.Starts));
        Assert.Single(_repeatedFailovers);
        Assert.Single(_crashes);
        Assert.Empty(_failures);
    }

    // [B]OUNDARY: A single successful check begins the recovery. If it fails, this is also the time to repeat the failover.
    // The fallback may be broken, for example because the main service was using its port. With enough failed checks, it gets a fresh start.
    [Fact]
    public async Task Restart_RepeatsFailover_WhenTheRecoveryFails()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy with { RecoveryThreshold = 3 });
        await FailOverAsync(machine);
        (_main.Status, _fallback.Status) = (HealthStatus.Running, HealthStatus.Crashed);

        // Act
        machine = Restart(machine, Policy with { RecoveryThreshold = 3 });
        await TickAsync(machine, times: 2);
        Assert.Equal(PairState.Recovering, machine.CurrentState);
        _main.Status = HealthStatus.Crashed;
        await TickUntilAsync(machine, PairState.FallbackActive);

        // Assert
        Assert.Equal((HealthStatus.Stopped, HealthStatus.Running), (_main.Status, _fallback.Status));
        Assert.Equal((2, 1, 2), (_main.Stops, _fallback.Stops, _fallback.Starts));
        Assert.Single(_failedRecoveries);
        Assert.Empty(_failures);

        await TickAsync(machine, times: 4);
        Assert.Equal(2, _main.Stops); // The failover is not repeated again.
        Assert.Empty(_repeatedFailovers);
    }

    // [B]OUNDARY: If only Warden was restarted, the fallback is in use. Single failed checks must not interrupt it, for example timeouts.
    // It gets a fresh start after the usual number of checks. If it fails during the repeated failover, the checks before it count as well.
    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    [InlineData(0)] // It only fails after the repeated failover.
    public async Task Restart_GivesFallbackAFreshStart_OnlyAfterEnoughFailedChecks(int failedChecks)
    {
        // Arrange: If the fallback hangs, starting it has no effect
        var policy = Policy with { AutomaticRecovery = false };
        var machine = await CreateHealthyPairAsync(policy);
        await FailOverAsync(machine);
        _fallback.OnStart = () => _fallback.StatusAfterStart = _fallback.Status == HealthStatus.Crashed ? HealthStatus.Crashed : HealthStatus.Running;

        // Act & Assert
        machine = Restart(machine, policy);
        await TickAsync(machine, times: 3 - failedChecks);
        _fallback.Status = HealthStatus.Crashed;
        await TickAsync(machine, times: failedChecks);
        Assert.Single(_repeatedFailovers);

        await TickAsync(machine, times: 2 - failedChecks);
        Assert.Equal((0, HealthStatus.Crashed, 0), (_fallback.Stops, _fallback.Status, _failures.Count));

        await TickAsync(machine);
        Assert.Equal((1, HealthStatus.Running, 1), (_fallback.Stops, _fallback.Status, _failures.Count));

        await TickAsync(machine, times: 2);
        Assert.Single(_recoveries);
    }

    // [B]OUNDARY: After its fresh start, the fallback may need some time to become ready. The checks before that no longer count,
    // and it is not interrupted again.
    [Fact]
    public async Task Restart_GivesFallbackTime_AfterItsFreshStart()
    {
        // Arrange
        var policy = Policy with { AutomaticRecovery = false };
        var machine = await CreateHealthyPairAsync(policy);
        await FailOverAsync(machine);
        (_fallback.Status, _fallback.StatusAfterStart) = (HealthStatus.Crashed, HealthStatus.Crashed);

        // Act & Assert: The failover is repeated after the third check
        machine = Restart(machine, policy);
        await TickAsync(machine, times: 3 + 2);
        Assert.Equal((1, 0), (_fallback.Stops, _failures.Count));

        await TickAsync(machine, times: 10);
        Assert.Equal((1, 1), (_fallback.Stops, _failures.Count));
    }

    // [I]NVERSE: A single failed check at the moment of the repeated failover changes nothing
    [Fact]
    public async Task Restart_DoesNotInterruptFallback_AfterASingleFailedCheck()
    {
        // Arrange
        var policy = Policy with { AutomaticRecovery = false };
        var machine = await CreateHealthyPairAsync(policy);
        await FailOverAsync(machine);

        // Act
        machine = Restart(machine, policy);
        await TickAsync(machine, times: 2);
        _fallback.Status = HealthStatus.Crashed;
        await TickAsync(machine);
        _fallback.Status = HealthStatus.Running;
        await TickAsync(machine, times: 100);

        // Assert
        Assert.Single(_repeatedFailovers);
        Assert.Equal(0, _fallback.Stops);
        Assert.Empty(_failures);
    }

    // [C]ROSS-CHECK: A fallback that is known to have failed is not in use, so it gets a fresh start without further checks.
    // Otherwise, Warden would already have started main again before that, and main could take the port of the fallback.
    [Fact]
    public async Task Restart_GivesFailedFallbackAFreshStart_WithoutFurtherChecks()
    {
        // Arrange
        var checkpoint = new PairCheckpoint(PairState.FallbackActive, _time.GetUtcNow()) { IsFallbackFailureReported = true };
        _fallback.Status = HealthStatus.Crashed;

        // Act: The main service only works for a single check
        var machine = CreateNewPair(Policy, checkpoint);
        await TickAsync(machine);
        Assert.Equal((PairState.Recovering, 0), (machine.CurrentState, _fallback.Stops));
        _main.Status = HealthStatus.Crashed;
        await TickAsync(machine);

        // Assert
        Assert.Equal((PairState.FallbackActive, HealthStatus.Stopped), (machine.CurrentState, _main.Status));
        Assert.Equal((1, 1, HealthStatus.Running), (_fallback.Stops, _fallback.Starts, _fallback.Status));
    }

    // [E]RROR: The main service may be running after a restart of the server. Until the failover is repeated, the fallback is
    // therefore not started, not even if its failure has already been reported. Both could need the same port.
    [Fact]
    public async Task Restart_DoesNotStartFallback_BeforeFailoverIsRepeated()
    {
        // Arrange
        var checkpoint = new PairCheckpoint(PairState.FallbackActive, _time.GetUtcNow()) { IsFallbackFailureReported = true };
        _main.Status = HealthStatus.Crashed;
        var mainWhenFallbackStarted = new List<HealthStatus>();
        _fallback.OnStart = () => mainWhenFallbackStarted.Add(_main.Status);

        // Act
        var machine = CreateNewPair(Policy with { AutomaticRecovery = false }, checkpoint);
        await TickAsync(machine, times: 5);

        // Assert
        Assert.Equal([HealthStatus.Stopped], mainWhenFallbackStarted);
        Assert.Single(_recoveries);
    }

    // [I]NVERSE: Once the outage is over, there is nothing to repeat. A later outage has a normal failover.
    [Fact]
    public async Task Restart_RepeatsNothing_AfterTheOutage()
    {
        // Arrange
        var policy = Policy with { AutomaticRecovery = false };
        var machine = await CreateHealthyPairAsync(policy);
        await FailOverAsync(machine);
        _main.Status = HealthStatus.Running;

        // Act
        machine = Restart(machine, policy);
        await TickUntilAsync(machine, PairState.Healthy);
        await FailOverAsync(machine);
        _main.Status = HealthStatus.Crashed; // Someone has started it by hand.
        await TickAsync(machine, times: 100);

        // Assert
        Assert.Empty(_repeatedFailovers);
        Assert.Equal((2, 2), (_main.Stops, _crashes.Count));
    }

    // [E]RROR: If the fallback cannot be started any more, this is a new problem
    [Fact]
    public async Task Restart_ReportsFallback_ThatCannotBeStartedAgain()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        await FailOverAsync(machine);
        (_fallback.Status, _fallback.StartError) = (HealthStatus.Stopped, new Exception("port in use"));

        // Act
        machine = Restart(machine);
        await TickAsync(machine, times: 3);

        // Assert
        Assert.Equal("The fallback for TestPair could not be started (port in use). The service may be unavailable. Warden keeps trying to start the fallback.",
            Assert.Single(_failures));
        Assert.Single(_crashes);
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

    // [B]OUNDARY: Like after a failover, Warden waits before it tries to start the main service.
    // The failover is repeated after the third check, so 10 seconds after the first one.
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
        Assert.Equal(restartedAt + 10 + 60, starts.First());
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

    // [C]ROSS-CHECK: If Warden crashes while main is returning, both services are running. After the restart, Warden still knows
    // whether it has started main itself. Only then, it stops main again when it is stopped.
    [Theory]
    [InlineData(true, "The main service is running, because Warden had already started it before.")]
    [InlineData(false, "The main service is running again, although Warden has not started it.")]
    public async Task Restart_RemembersWhoStartedMain(bool isStartedByWarden, string expectedReason)
    {
        // Arrange
        var policy = Policy with { RecoveryThreshold = 5, AutomaticRecovery = isStartedByWarden };
        var machine = await CreateHealthyPairAsync(policy);
        await FailOverAsync(machine);
        if (!isStartedByWarden)
            _main.Status = HealthStatus.Running;
        await TickUntilAsync(machine, PairState.Recovering);

        // Act: The second crash comes before the next check
        machine = Restart(Restart(machine, policy), policy);
        await TickAsync(machine, times: 2);
        var (state, reason) = (machine.CurrentState, _stateChanges.Last().Reason);
        await machine.ShutDownAsync();

        // Assert
        Assert.Equal((PairState.Recovering, expectedReason), (state, reason));
        Assert.Equal((isStartedByWarden ? HealthStatus.Stopped : HealthStatus.Running, HealthStatus.Running), (_main.Status, _fallback.Status));
    }

    // [I]NVERSE: Once Warden has stopped main, it no longer counts as started by Warden, not even after a restart
    [Fact]
    public async Task Restart_LeavesMainAlone_WhenItWasStartedByHandAfterAFailedRecovery()
    {
        // Arrange: The first attempt fails, so Warden stops main again. Then, someone starts it.
        var machine = await CreateHealthyPairAsync(Policy);
        _main.StatusAfterStart = HealthStatus.Crashed;
        await FailOverAsync(machine);
        await TickUntilAsync(machine, PairState.Recovering);
        await TickUntilAsync(machine, PairState.FallbackActive);
        _main.Status = HealthStatus.Running;

        // Act
        machine = Restart(machine);
        await TickAsync(machine);
        await machine.ShutDownAsync();

        // Assert
        Assert.Equal((PairState.Recovering, HealthStatus.Running), (machine.CurrentState, _main.Status));
    }

    // [C]ROSS-CHECK: Without a fallback, main keeps running when Warden is stopped. A failed recovery is still only reported once.
    [Fact]
    public async Task Restart_DoesNotReportFailedRecoveryAgain_WithoutFallback()
    {
        // Arrange: The first attempt has already been reported. During the second one, Warden is stopped.
        (_fallback.IsNone, _fallback.IsObserveOnly) = (true, true);
        _main.StatusAfterStart = HealthStatus.Crashed;
        var machine = await CreateHealthyPairAsync(Policy);
        _main.Status = HealthStatus.Crashed;
        await TickUntilAsync(machine, PairState.Recovering);
        await TickUntilAsync(machine, PairState.MainDown);
        _main.StatusAfterStart = HealthStatus.Running;
        await TickUntilAsync(machine, PairState.Recovering);
        await machine.ShutDownAsync();

        // Act
        machine = Restart(machine);
        await TickUntilAsync(machine, PairState.Recovering);
        _main.Status = HealthStatus.Crashed;
        await TickUntilAsync(machine, PairState.MainDown);

        // Assert
        Assert.Single(_failedRecoveries);
    }

    // [B]OUNDARY: If one of the services is replaced by another one in the settings, nothing has been reported about it yet.
    // The outage itself goes on, and Warden still reports its end.
    [Theory]
    [InlineData("Old main, Old fallback", 0)]
    [InlineData("Old main, New fallback", 1)]
    public async Task Restart_OnlyForgetsReports_WhenAServiceWasReplaced(string newTargets, int expectedReports)
    {
        // Arrange
        var checkpoint = new PairCheckpoint(PairState.FallbackActive, _time.GetUtcNow() - TimeSpan.FromMinutes(5))
        {
            Targets = "Old main, Old fallback",
            IsRecoveryFailureReported = true,
            IsFallbackFailureReported = true,
            IsFallbackStopFailureReported = true,
            IsMainStartedByWarden = true
        };
        (_main.Status, _main.StatusAfterStart) = (HealthStatus.Crashed, HealthStatus.Crashed);
        _fallback.StartError = new Exception("port in use");

        // Act
        var machine = CreateNewPair(Policy, checkpoint, newTargets);
        var restored = machine.Checkpoint;
        await TickAsync(machine, times: 20);

        // Assert
        Assert.Equal(expectedReports == 0 ? checkpoint : new PairCheckpoint(checkpoint.State, checkpoint.StateChangedAt) { Targets = newTargets }, restored);
        Assert.Equal((expectedReports, expectedReports, 0), (_failures.Count, _failedRecoveries.Count, _crashes.Count));
    }

    // [B]OUNDARY: If the old fallback could not be stopped, this does not mean anything for the new one.
    // Otherwise, Warden would report that the fallback is no longer running, although the old one still is.
    [Fact]
    public async Task Restart_DoesNotReportEndOfProblem_WhenFallbackWasReplaced()
    {
        // Arrange
        var checkpoint = new PairCheckpoint(PairState.Healthy, _time.GetUtcNow()) { Targets = "Old", IsFallbackStopFailureReported = true };

        // Act
        var machine = CreateNewPair(Policy, checkpoint, "New");
        await TickAsync(machine, times: 10);

        // Assert
        Assert.Equal((PairState.Healthy, HealthStatus.Stopped), (machine.CurrentState, _fallback.Status));
        Assert.Empty(_fallbackStops);
    }

    // [B]OUNDARY: A maintenance has nothing to do with the services, so the last reminder still counts
    [Fact]
    public async Task Restart_KeepsLastReminder_WhenAServiceWasReplaced()
    {
        // Arrange
        var lastReminder = _time.GetUtcNow() - TimeSpan.FromHours(1);
        var checkpoint = new PairCheckpoint(PairState.Maintenance, lastReminder - TimeSpan.FromHours(24)) { Targets = "Old", MaintenanceReportedAt = lastReminder };

        // Act
        var machine = CreateNewPair(Policy, checkpoint, "New");
        await TickAsync(machine);

        // Assert
        Assert.Equal((PairState.Maintenance, lastReminder), (machine.CurrentState, machine.Checkpoint.MaintenanceReportedAt));
        Assert.Empty(_maintenanceChanges);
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

    // [B]OUNDARY: A reminder can become due while Warden is not running. It must not be skipped, for example because of a restart every night.
    [Fact]
    public async Task Restart_DoesNotSkipReminders()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        await machine.SetMaintenanceAsync(true);
        _maintenanceChanges.Clear();
        _time.Advance(-TimeSpan.FromMinutes(2) + TimeSpan.FromHours(24));

        // Act
        for (var day = 1; day <= 3; day++)
        {
            machine = Restart(machine);
            await TickAsync(machine, times: 2);
            _time.Advance(TimeSpan.FromHours(24) - TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(10));
        }

        // Assert
        Assert.Equal(
            ["24", "48", "72"],
            _maintenanceChanges.Select(message => message.Replace("TestPair has been in maintenance mode for ", "").Split(' ')[0]));
    }

    // [B]OUNDARY: If the clock was set back, the last report seems to be in the future. It then counts as a report from now.
    // Otherwise, there would be no reminder until that time if Warden is restarted every day.
    [Fact]
    public async Task Restart_RemindsAfter24Hours_WhenTheLastReportIsInTheFuture()
    {
        // Arrange
        var start = _time.GetUtcNow();
        var checkpoint = new PairCheckpoint(PairState.Maintenance, start - TimeSpan.FromDays(1)) { MaintenanceReportedAt = start + TimeSpan.FromDays(30) };

        // Act
        var machine = CreateNewPair(Policy, checkpoint);
        var lastReportAt = machine.Checkpoint.MaintenanceReportedAt;
        _time.Advance(TimeSpan.FromHours(23.5));
        machine = Restart(machine);
        await TickAsync(machine);
        var remindersBefore = _maintenanceChanges.Count;
        _time.Advance(TimeSpan.FromHours(0.5));
        await TickAsync(machine);

        // Assert
        Assert.Equal((start, 0, 1), (lastReportAt, remindersBefore, _maintenanceChanges.Count));
    }

    // [B]OUNDARY: If the clock was set back during the restart, the last report seems to be in the future. The next reminder
    // still follows after 24 hours. While Warden is running, changes of the clock do not matter at all.
    [Fact]
    public async Task Restart_RemindsAfter24Hours_EvenIfTheClockWasChanged()
    {
        // Arrange
        var time = new ChangedClock(_time);
        var checkpoint = new PairCheckpoint(PairState.Maintenance, _time.GetUtcNow() + TimeSpan.FromHours(30));
        var machine = new PairStateMachine("TestPair", _main, _fallback, Policy, time, checkpoint);
        var reminders = new List<string>();
        machine.On<MaintenanceChanged>(change => reminders.Add(change.Message));

        // Act & Assert
        time.Change = TimeSpan.FromDays(60);
        await machine.TickAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromHours(24) - TimeSpan.FromTicks(1));
        time.Change = TimeSpan.FromDays(-60);
        await machine.TickAsync(CancellationToken.None);
        Assert.Empty(reminders);

        _time.Advance(TimeSpan.FromTicks(1));
        await machine.TickAsync(CancellationToken.None);
        await machine.TickAsync(CancellationToken.None);
        Assert.Equal(["TestPair has been in maintenance mode for 24 hours. There is still no failover."], reminders);

        time.Change = TimeSpan.Zero;
        _time.Advance(TimeSpan.FromHours(24));
        await machine.TickAsync(CancellationToken.None);
        Assert.Equal(2, reminders.Count);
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
        Assert.Equal(restartedAt + 10 + 5, starts.First()); // Like after a failover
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
    [InlineData(PairState.FallbackActive, true, true, false, false)]
    [InlineData(PairState.FallbackActive, false, false, true, true)]
    [InlineData(PairState.Maintenance, false, false, false, false)]
    public void Checkpoint_IsTheSame_AfterRestart(PairState state, bool startedByWarden, bool recoveryFailed, bool fallbackFailed, bool stopFailed)
    {
        // Arrange
        var checkpoint = new PairCheckpoint(state, _time.GetUtcNow() - TimeSpan.FromHours(3))
        {
            Targets = "Container main, Container fallback",
            MaintenanceReportedAt = state == PairState.Maintenance ? _time.GetUtcNow() - TimeSpan.FromHours(1) : null,
            IsMainStartedByWarden = startedByWarden,
            IsRecoveryFailureReported = recoveryFailed,
            IsFallbackFailureReported = fallbackFailed,
            IsFallbackStopFailureReported = stopFailed
        };

        // Act
        var machine = CreateNewPair(Policy, checkpoint, "Container main, Container fallback");

        // Assert
        Assert.Equal(checkpoint, machine.Checkpoint);
    }
}
