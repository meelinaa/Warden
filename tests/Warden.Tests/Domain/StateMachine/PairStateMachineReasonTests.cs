using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;

namespace Warden.Tests.Domain.StateMachine;

/// <summary>
/// Every change of the state has a time and a reason, for the log and the history.
/// </summary>
public class PairStateMachineReasonTests : PairSimulation
{
    private static readonly PairPolicy Policy = new() { FailureThreshold = 3, RecoveryThreshold = 2, RecoveryDelay = TimeSpan.FromSeconds(60) };

    private IEnumerable<string> Changes => _stateChanges.Select(change => $"{change.From} -> {change.To}: {change.Reason}");

    // [R]IGHT: The reasons explain a whole outage with the return to the main service
    [Fact]
    public async Task StateChanges_ExplainAWholeOutage()
    {
        // Arrange
        var machine = CreateNewPair(Policy);

        // Act
        await TickAsync(machine);
        await FailOverAsync(machine);
        await TickUntilAsync(machine, PairState.Healthy);

        // Assert
        Assert.Equal(
            [
                "Startup -> Healthy: The main service is running.",
                "Healthy -> Degraded: The main service failed 1 check (status: Crashed).",
                "Degraded -> FallbackActive: The main service failed 3 checks in a row (status: Crashed).",
                "FallbackActive -> Recovering: Warden has started the main service again.",
                "Recovering -> Healthy: The main service is stable. It has passed 2 checks in a row."
            ],
            Changes);
    }

    // [R]IGHT: A short problem does not lead to a failover
    [Fact]
    public async Task StateChanges_ExplainAShortProblem()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);

        // Act
        _main.Status = HealthStatus.Stopped;
        await TickAsync(machine);
        _main.Status = HealthStatus.Running;
        await TickAsync(machine);

        // Assert
        Assert.Equal(
            ["Healthy -> Degraded: The main service failed 1 check (status: Stopped).", "Degraded -> Healthy: The main service is healthy again."],
            Changes.Skip(1));
    }

    // [B]OUNDARY: With a threshold of 1, a single check is enough
    [Fact]
    public async Task StateChanges_ExplainSwitchesAfterASingleCheck()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy with { FailureThreshold = 1, RecoveryThreshold = 1, AutomaticRecovery = false });

        // Act: Someone starts the main service by hand
        await FailOverAsync(machine);
        _main.Status = HealthStatus.Running;
        await TickUntilAsync(machine, PairState.Healthy);

        // Assert
        Assert.Equal(
            [
                "Degraded -> FallbackActive: The main service failed 1 check (status: Crashed).",
                "FallbackActive -> Recovering: The main service is running again, although Warden has not started it.",
                "Recovering -> Healthy: The main service is stable. It has passed 1 check."
            ],
            Changes.Skip(2));
    }

    // [E]RROR: The reasons show why the return to the main service has failed
    [Fact]
    public async Task StateChanges_ExplainAFailedRecovery()
    {
        // Arrange: At first, the main service cannot be started. Later, it is started but not healthy.
        _main.StatusAfterStart = HealthStatus.Crashed;
        _main.StartError = new Exception("port in use");
        var machine = await CreateHealthyPairAsync(Policy);
        await FailOverAsync(machine);
        _stateChanges.Clear();

        // Act
        await TickUntilAsync(machine, PairState.Recovering);
        await TickUntilAsync(machine, PairState.FallbackActive);
        _main.StartError = null;
        await TickUntilAsync(machine, PairState.Recovering);
        await TickUntilAsync(machine, PairState.FallbackActive);

        // Assert
        Assert.Equal(
            [
                "FallbackActive -> Recovering: Warden has tried to start the main service again (port in use).",
                "Recovering -> FallbackActive: The return to the main service failed. It could not be started (port in use).",
                "FallbackActive -> Recovering: Warden has started the main service again.",
                "Recovering -> FallbackActive: The return to the main service failed. It is not healthy (status: Crashed)."
            ],
            Changes);
    }

    // [R]IGHT: The reasons show who has ended the recovery
    [Theory]
    [InlineData("stop", "Recovering -> FallbackActive: Warden is being stopped, so it ends the recovery.")]
    [InlineData("removal", "Recovering -> FallbackActive: The pair is being removed, so Warden ends the recovery.")]
    [InlineData("maintenance", "Recovering -> FallbackActive: The maintenance mode has been turned on, so Warden ends the recovery.")]
    public async Task StateChanges_ExplainTheEndOfTheRecovery(string cause, string expected)
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy with { RecoveryThreshold = 100 });
        await FailOverAsync(machine);
        await TickUntilAsync(machine, PairState.Recovering);
        await TickAsync(machine);
        _stateChanges.Clear();

        // Act
        await (cause switch
        {
            "maintenance" => machine.SetMaintenanceAsync(true),
            "removal" => machine.ShutDownAsync(isRemoved: true),
            _ => machine.ShutDownAsync()
        });

        // Assert
        Assert.Equal(expected, Changes.First());
    }

    // [R]IGHT: The reasons also show when a maintenance begins and ends
    [Fact]
    public async Task StateChanges_ExplainTheMaintenance()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        _stateChanges.Clear();

        // Act
        await machine.SetMaintenanceAsync(true);
        await machine.SetMaintenanceAsync(false);

        // Assert
        Assert.Equal(
            ["Healthy -> Maintenance: The maintenance mode has been turned on.", "Maintenance -> Startup: The maintenance mode has been turned off."],
            Changes);
    }

    // [C]ROSS-CHECK: The event, the API and the log show the same change
    [Fact]
    public async Task StateChanges_HaveTheSameTimeAsTheSnapshot()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        _time.Advance(TimeSpan.FromMinutes(3));
        _main.Status = HealthStatus.Crashed;

        // Act
        await machine.TickAsync(CancellationToken.None);

        // Assert
        var change = _stateChanges.Last();
        Assert.Equal((_time.GetUtcNow(), _time.GetUtcNow()), (change.Time, machine.Snapshot.StateChangedAt));
        Assert.Equal("The state has changed from Healthy to Degraded. The main service failed 1 check (status: Crashed).", change.Message);
    }
}
