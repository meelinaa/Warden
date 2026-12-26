using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;

namespace Warden.Tests.Domain.StateMachine;

/// <summary>
/// Tests what happens when Warden is stopped. After that, nobody supervises the services.
/// </summary>
public class PairStateMachineShutdownTests : PairSimulation
{
    private static readonly PairPolicy Policy = new() { FailureThreshold = 2, RecoveryThreshold = 3 };

    /// <summary>
    /// Creates a pair in Recovering. Warden has started the main service again, and both services are running.
    /// </summary>
    private async Task<PairStateMachine> CreateRecoveringPairAsync()
    {
        var machine = await CreateHealthyPairAsync(Policy);
        await FailOverAsync(machine);
        await TickUntilAsync(machine, PairState.Recovering);
        await TickAsync(machine);
        Assert.Equal((HealthStatus.Running, HealthStatus.Running), (_main.Status, _fallback.Status));
        return machine;
    }

    // [R]IGHT: Without supervision, both services could do the same work for a long time. The main service
    // has not proved yet that it is stable, so only the fallback keeps running.
    [Fact]
    public async Task ShutDownAsync_StopsMain_DuringRecovery()
    {
        // Arrange
        var machine = await CreateRecoveringPairAsync();
        var (mainStops, fallbackStarts) = (_main.Stops, _fallback.Starts);

        // Act
        await machine.ShutDownAsync();

        // Assert
        Assert.Equal((HealthStatus.Stopped, HealthStatus.Running), (_main.Status, _fallback.Status));
        Assert.Equal((1, 0, 0), (_main.Stops - mainStops, _fallback.Starts - fallbackStarts, _fallback.Stops));
        Assert.Equal(PairState.FallbackActive, machine.CurrentState);

        // It is no failure, so there is no email. The log shows the change.
        Assert.Empty(_failedRecoveries);
        Assert.Equal("Recovering -> FallbackActive", Transitions.Last());
    }

    // [C]ROSS-CHECK: After its next start, Warden tries the recovery again
    [Fact]
    public async Task Pair_Recovers_AfterRestartOfWarden()
    {
        // Arrange
        var machine = await CreateRecoveringPairAsync();
        await machine.ShutDownAsync();

        // Act
        var newMachine = CreateNewPair(Policy);
        await TickUntilAsync(newMachine, PairState.FallbackActive);
        await TickUntilAsync(newMachine, PairState.Healthy);

        // Assert
        Assert.Equal((HealthStatus.Running, HealthStatus.Stopped), (_main.Status, _fallback.Status));
    }

    // [I]NVERSE: Someone has started the main service by hand, so Warden must not stop it
    [Fact]
    public async Task ShutDownAsync_StopsNothing_WhenMainWasStartedByHand()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        await FailOverAsync(machine);
        await _main.StartAsync();
        await TickUntilAsync(machine, PairState.Recovering);
        var stops = _main.Stops;

        // Act
        await machine.ShutDownAsync();

        // Assert
        Assert.Equal((stops, HealthStatus.Running), (_main.Stops, _main.Status));
        Assert.Equal(PairState.Recovering, machine.CurrentState);
    }

    // [B]OUNDARY: Warden has started main in an earlier outage. In the next one, main cannot be stopped but works again on its own.
    // It is not Warden that has brought it back this time, so it must not be stopped.
    [Fact]
    public async Task ShutDownAsync_StopsNothing_WhenMainWasOnlyStartedInAnEarlierOutage()
    {
        // Arrange
        var machine = await CreateRecoveringPairAsync();
        await TickUntilAsync(machine, PairState.Healthy);
        _main.StopError = new Exception("access denied");
        await FailOverAsync(machine);
        _main.Status = HealthStatus.Running;
        await TickUntilAsync(machine, PairState.Recovering);
        await TickAsync(machine);
        var stops = _main.Stops;

        // Act
        await machine.ShutDownAsync();

        // Assert
        Assert.Equal((stops, PairState.Recovering), (_main.Stops, machine.CurrentState));
        Assert.Equal("The main service is running again, although Warden has not started it.", _stateChanges.Last().Reason);
    }

    // [C]ROSS-CHECK: If main cannot be stopped after a failed recovery, it still counts as started by Warden
    [Fact]
    public async Task ShutDownAsync_TriesToStopMain_WhenItCouldNotBeStoppedBefore()
    {
        // Arrange
        var machine = await CreateRecoveringPairAsync();
        (_main.Status, _main.StopError) = (HealthStatus.Crashed, new Exception("access denied"));
        await TickUntilAsync(machine, PairState.FallbackActive);
        (_main.Status, _main.StopError) = (HealthStatus.Running, null);
        await TickUntilAsync(machine, PairState.Recovering);
        await TickAsync(machine);

        // Act
        await machine.ShutDownAsync();

        // Assert
        Assert.Equal((HealthStatus.Stopped, HealthStatus.Running), (_main.Status, _fallback.Status));
        Assert.Contains(_stateChanges, change => change.Reason == "The main service is running, because Warden had already started it before.");
    }

    // [B]OUNDARY: After a failed attempt to stop main, it can still stop later. If someone starts it again after that, it was not Warden.
    [Fact]
    public async Task ShutDownAsync_StopsNothing_WhenMainStoppedLateAndWasStartedByHand()
    {
        // Arrange
        var machine = await CreateRecoveringPairAsync();
        (_main.Status, _main.StopError) = (HealthStatus.Crashed, new Exception("no reaction"));
        await TickUntilAsync(machine, PairState.FallbackActive);
        (_main.Status, _main.StopError) = (HealthStatus.Stopped, null);
        await TickAsync(machine);
        _main.Status = HealthStatus.Running;
        await TickUntilAsync(machine, PairState.Recovering);

        // Act
        await machine.ShutDownAsync();

        // Assert
        Assert.Equal((PairState.Recovering, HealthStatus.Running), (machine.CurrentState, _main.Status));
        Assert.Equal("The main service is running again, although Warden has not started it.", _stateChanges.Last().Reason);
    }

    // [E]RROR: If the fallback is not running, stopping the main service could leave nothing running
    [Theory]
    [InlineData(HealthStatus.Stopped)]
    [InlineData(HealthStatus.Crashed)]
    [InlineData(HealthStatus.StartPending)]
    [InlineData(HealthStatus.Paused)]
    public async Task ShutDownAsync_StopsNothing_WhenFallbackIsNotRunning(HealthStatus fallbackStatus)
    {
        // Arrange
        var machine = await CreateRecoveringPairAsync();
        _fallback.Status = fallbackStatus;
        await TickAsync(machine); // Not enough successful checks for Healthy yet
        Assert.Equal(PairState.Recovering, machine.CurrentState);
        var stops = _main.Stops;

        // Act
        await machine.ShutDownAsync();

        // Assert
        Assert.Equal((stops, HealthStatus.Running), (_main.Stops, _main.Status));
    }

    // [B]OUNDARY: A fallback that Warden can only check is always running. Stopping the main service would have no benefit.
    [Fact]
    public async Task ShutDownAsync_StopsNothing_WhenFallbackCanOnlyBeChecked()
    {
        // Arrange
        (_fallback.IsObserveOnly, _fallback.Status) = (true, HealthStatus.Running);
        var machine = await CreateRecoveringPairAsync();
        var stops = _main.Stops;

        // Act
        await machine.ShutDownAsync();

        // Assert
        Assert.Equal((stops, HealthStatus.Running), (_main.Stops, _main.Status));
    }

    // [I]NVERSE: In all other states, nothing is started or stopped
    [Theory]
    [InlineData(PairState.Startup)]
    [InlineData(PairState.Healthy)]
    [InlineData(PairState.Degraded)]
    [InlineData(PairState.FallbackActive)]
    public async Task ShutDownAsync_DoesNothing_InOtherStates(PairState state)
    {
        // Arrange
        var machine = CreateNewPair(Policy);
        if (state != PairState.Startup)
            await TickAsync(machine);

        if (state is PairState.Degraded or PairState.FallbackActive)
        {
            _main.Status = HealthStatus.Crashed;
            await TickUntilAsync(machine, state);
        }

        var calls = (_main.Starts, _main.Stops, _fallback.Starts, _fallback.Stops);

        // Act
        await machine.ShutDownAsync();

        // Assert
        Assert.Equal(calls, (_main.Starts, _main.Stops, _fallback.Starts, _fallback.Stops));
        Assert.Equal(state, machine.CurrentState);
    }

    // [E]RROR: A failed stop is logged, but it must not prevent the end of Warden
    [Fact]
    public async Task ShutDownAsync_ReportsFailedStop()
    {
        // Arrange
        var machine = await CreateRecoveringPairAsync();
        _main.StopError = new Exception("access denied");
        _failedOperations.Clear();

        // Act
        await machine.ShutDownAsync();

        // Assert
        Assert.Equal(["Failed to stop main target for 'TestPair': access denied"], _failedOperations);
    }
}
