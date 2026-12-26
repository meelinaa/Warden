using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Domain.StateMachine;

public class PairStateMachineMaintenanceTests : PairSimulation
{
    private static readonly PairPolicy Policy = new() { FailureThreshold = 3, RecoveryThreshold = 2, RecoveryDelay = TimeSpan.FromSeconds(60) };

    private (int, int, int, int) Calls => (_main.Starts, _main.Stops, _fallback.Starts, _fallback.Stops);

    private async Task<PairStateMachine> CreatePairAsync(PairState state)
    {
        var machine = CreateNewPair(Policy);
        if (state == PairState.Startup)
            return machine;

        await TickAsync(machine);
        if (state == PairState.Healthy)
            return machine;

        _main.Status = HealthStatus.Crashed;
        await TickUntilAsync(machine, state);
        return machine;
    }

    // [R]IGHT: During maintenance, nothing is started or stopped, whatever happens. The API still shows the current health.
    [Theory]
    [InlineData(PairState.Startup)]
    [InlineData(PairState.Healthy)]
    [InlineData(PairState.Degraded)]
    [InlineData(PairState.FallbackActive)]
    public async Task Maintenance_LeavesServicesAlone(PairState state)
    {
        // Arrange
        var machine = await CreatePairAsync(state);
        var calls = Calls;

        // Act & Assert
        await machine.SetMaintenanceAsync(true);
        foreach (var mainStatus in Enum.GetValues<HealthStatus>())
        {
            foreach (var fallbackStatus in Enum.GetValues<HealthStatus>())
            {
                (_main.Status, _fallback.Status) = (mainStatus, fallbackStatus);
                await TickAsync(machine, times: 5);
                Assert.Equal(
                    (PairState.Maintenance, mainStatus, fallbackStatus, _time.GetUtcNow().AddSeconds(-5)),
                    (machine.CurrentState, machine.LastMainHealth, machine.LastFallbackHealth, machine.Snapshot.LastCheckedAt));
            }
        }

        Assert.Equal(calls, Calls);
    }

    // [B]OUNDARY: A pair without a fallback has another state after a failover. Maintenance is also possible there.
    [Fact]
    public async Task Maintenance_IsPossible_WithoutFallback()
    {
        // Arrange
        (_fallback.IsNone, _fallback.IsObserveOnly) = (true, true);
        var machine = await CreatePairAsync(PairState.MainDown);
        var calls = Calls;

        // Act
        await machine.SetMaintenanceAsync(true);
        await TickAsync(machine, times: 100);

        // Assert
        Assert.Equal(PairState.Maintenance, machine.CurrentState);
        Assert.Equal(calls, Calls);
    }

    // [R]IGHT: During a recovery, both services are running. Like at the end of Warden, only the fallback keeps running.
    [Fact]
    public async Task Maintenance_CancelsRecovery()
    {
        // Arrange
        var machine = await CreatePairAsync(PairState.Recovering);
        var (mainStops, fallbackStops) = (_main.Stops, _fallback.Stops);
        Assert.Equal((HealthStatus.Running, HealthStatus.Running), (_main.Status, _fallback.Status));

        // Act
        await machine.SetMaintenanceAsync(true);
        await TickAsync(machine, times: 100);

        // Assert
        Assert.Equal((HealthStatus.Stopped, HealthStatus.Running), (_main.Status, _fallback.Status));
        Assert.Equal((1, 0), (_main.Stops - mainStops, _fallback.Stops - fallbackStops));
        Assert.Equal(PairState.Maintenance, machine.CurrentState);
    }

    // [I]NVERSE: Someone has started the main service by hand, so Warden must not stop it
    [Fact]
    public async Task Maintenance_LeavesMainAlone_WhenItWasStartedByHand()
    {
        // Arrange
        var machine = await CreatePairAsync(PairState.FallbackActive);
        await _main.StartAsync();
        await TickAsync(machine);
        Assert.Equal(PairState.Recovering, machine.CurrentState);
        var calls = Calls;

        // Act
        await machine.SetMaintenanceAsync(true);
        await TickAsync(machine, times: 100);

        // Assert
        Assert.Equal((PairState.Maintenance, calls), (machine.CurrentState, Calls));
    }

    // [C]ROSS-CHECK: Afterwards, the pair begins from the start. Failures before the maintenance no longer count.
    [Fact]
    public async Task EndOfMaintenance_ResetsFailures()
    {
        // Arrange: Two of three failures
        var machine = await CreatePairAsync(PairState.Degraded);
        await TickAsync(machine);

        // Act
        await machine.SetMaintenanceAsync(true);
        await TickAsync(machine, times: 10);
        await machine.SetMaintenanceAsync(false);

        // Assert
        Assert.Equal(PairState.Startup, machine.CurrentState);

        await TickAsync(machine, times: 2);
        Assert.Equal((PairState.Degraded, 0), (machine.CurrentState, _fallback.Starts));

        await TickAsync(machine);
        Assert.Equal((PairState.FallbackActive, 1), (machine.CurrentState, _fallback.Starts));
    }

    // [C]ROSS-CHECK: If the main service could not be started before the maintenance, the pauses have become long.
    // After the maintenance, the problem is probably solved, so they begin from the start.
    [Fact]
    public async Task EndOfMaintenance_ResetsPauses()
    {
        // Arrange: The first pause takes 60 seconds, the fourth one 8 minutes
        _main.StatusAfterStart = HealthStatus.Crashed;
        var machine = await CreatePairAsync(PairState.FallbackActive);
        for (var i = 0; i < 3; i++)
        {
            await TickUntilAsync(machine, PairState.Recovering);
            await TickUntilAsync(machine, PairState.FallbackActive);
        }

        // Act
        await machine.SetMaintenanceAsync(true);
        await machine.SetMaintenanceAsync(false);
        await TickUntilAsync(machine, PairState.FallbackActive);
        var failoverAt = machine.Snapshot.StateChangedAt;
        await TickUntilAsync(machine, PairState.Recovering);

        // Assert
        Assert.Equal(TimeSpan.FromSeconds(60), machine.Snapshot.StateChangedAt - failoverAt);
    }

    // [C]ROSS-CHECK: A problem that was reported before the maintenance is reported again if it still exists
    [Fact]
    public async Task EndOfMaintenance_ReportsProblemWithFallbackAgain()
    {
        // Arrange
        (_fallback.Status, _fallback.StopError) = (HealthStatus.Running, new Exception("access denied"));
        var machine = await CreatePairAsync(PairState.Healthy);
        await TickAsync(machine, times: 100);
        Assert.Single(_failedFallbackStops);

        // Act
        await machine.SetMaintenanceAsync(true);
        await TickAsync(machine, times: 10);
        await machine.SetMaintenanceAsync(false);
        await TickAsync(machine, times: 100);

        // Assert
        Assert.Equal(2, _failedFallbackStops.Count);
    }

    // [C]ROSS-CHECK: The pauses between the attempts to stop the fallback also begin from the start
    [Fact]
    public async Task EndOfMaintenance_ResetsPausesForStoppingFallback()
    {
        // Arrange: The pause has grown to 1 minute, and the last attempt was just now
        (_fallback.Status, _fallback.StopError) = (HealthStatus.Running, new Exception("access denied"));
        var machine = await CreatePairAsync(PairState.Healthy);
        await TickAsync(machine, times: 100);
        for (var stops = _fallback.Stops; _fallback.Stops == stops;)
            await TickAsync(machine);

        // Act
        await machine.SetMaintenanceAsync(true);
        await machine.SetMaintenanceAsync(false);
        _fallback.StopError = null;
        await TickAsync(machine, times: 3);

        // Assert
        Assert.Equal((PairState.Healthy, HealthStatus.Stopped), (machine.CurrentState, _fallback.Status));
    }

    // [R]IGHT: After the maintenance, Warden makes sure that only the main service is running
    [Fact]
    public async Task EndOfMaintenance_StopsFallback_WhenBothServicesAreRunning()
    {
        // Arrange
        var machine = await CreatePairAsync(PairState.FallbackActive);
        await machine.SetMaintenanceAsync(true);
        await _main.StartAsync();

        // Act
        await machine.SetMaintenanceAsync(false);
        await TickAsync(machine, times: 2);

        // Assert
        Assert.Equal(PairState.Healthy, machine.CurrentState);
        Assert.Equal((HealthStatus.Running, HealthStatus.Stopped), (_main.Status, _fallback.Status));
    }

    // [C]ROSS-CHECK: During the maintenance, someone may have stopped dependent services on purpose. Warden must not start them later.
    [Fact]
    public async Task EndOfMaintenance_ForgetsDependents()
    {
        // Arrange
        var machine = await CreatePairAsync(PairState.Healthy);
        await machine.SetMaintenanceAsync(true);
        Assert.Equal((0, 0), (_main.DependentsForgotten, _fallback.DependentsForgotten));

        // Act
        await machine.SetMaintenanceAsync(false);

        // Assert
        Assert.Equal((1, 1), (_main.DependentsForgotten, _fallback.DependentsForgotten));
    }

    // [R]IGHT: The admin is informed at the beginning, every 24 hours and at the end, so nobody forgets the maintenance
    [Fact]
    public async Task Maintenance_IsReported()
    {
        // Arrange
        var machine = await CreatePairAsync(PairState.Healthy);
        var messages = new List<(double Hour, string Message)>();
        var start = _time.GetUtcNow();
        machine.On<MaintenanceChanged>(change => messages.Add(((_time.GetUtcNow() - start).TotalHours, change.Message)));

        // Act
        await machine.SetMaintenanceAsync(false); // Not active yet, so nothing happens
        for (var second = 0; second < 49 * 60 * 60; second += 5)
        {
            await machine.SetMaintenanceAsync(true); // The worker does this before every check
            await TickAsync(machine);
        }

        await machine.SetMaintenanceAsync(false);
        await machine.SetMaintenanceAsync(false);

        // Assert
        Assert.Equal(
            [
                (0, "TestPair is in maintenance mode. Warden still checks its services, but neither starts nor stops them, so there is no failover."),
                (24, "TestPair has been in maintenance mode for 24 hours. There is still no failover."),
                (48, "TestPair has been in maintenance mode for 48 hours. There is still no failover."),
                (49, "The maintenance of TestPair has ended. Warden starts and stops its services again if necessary.")
            ],
            messages);
        Assert.Empty(_crashes);
    }

    // [C]ROSS-CHECK: Every maintenance has its own 24 hours
    [Fact]
    public async Task Maintenance_CountsTimeFromItsOwnStart()
    {
        // Arrange
        var machine = await CreatePairAsync(PairState.Healthy);
        await machine.SetMaintenanceAsync(true);
        _time.Advance(TimeSpan.FromHours(25));
        await TickAsync(machine);
        await machine.SetMaintenanceAsync(false);
        await machine.SetMaintenanceAsync(true);
        _maintenanceChanges.Clear();

        // Act & Assert
        _time.Advance(TimeSpan.FromHours(24) - TimeSpan.FromTicks(1));
        await machine.TickAsync(CancellationToken.None);
        Assert.Empty(_maintenanceChanges);

        _time.Advance(TimeSpan.FromTicks(1));
        await machine.TickAsync(CancellationToken.None);
        Assert.Equal(["TestPair has been in maintenance mode for 24 hours. There is still no failover."], _maintenanceChanges);
    }
}
