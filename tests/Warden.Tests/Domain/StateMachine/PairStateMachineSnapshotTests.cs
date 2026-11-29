using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;

namespace Warden.Tests.Domain.StateMachine;

/// <summary>
/// Tests the status that other threads can see, for example the API.
/// </summary>
public class PairStateMachineSnapshotTests : PairSimulation
{
    // [C]ROSS-CHECK: The main service is checked first. Until the fallback has been checked as well, all values are still the old ones.
    // Otherwise, the API would mix old and new values.
    [Fact]
    public async Task Status_DoesNotMixOldAndNewValues()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(PairPolicy.Default);
        await TickAsync(machine);
        (_main.Status, _fallback.Status) = (HealthStatus.Crashed, HealthStatus.Paused);

        (PairState, HealthStatus?, HealthStatus?)? duringCheck = null;
        _fallback.OnCheck = () => duringCheck = (machine.CurrentState, machine.LastMainHealth, machine.LastFallbackHealth);

        // Act
        await TickAsync(machine);

        // Assert
        Assert.Equal((PairState.Healthy, HealthStatus.Running, HealthStatus.Stopped), duringCheck);
        Assert.Equal((PairState.Degraded, HealthStatus.Crashed, HealthStatus.Paused),
            (machine.CurrentState, machine.LastMainHealth, machine.LastFallbackHealth));
    }

    // [R]IGHT: A failover can take minutes. During this time, the status already shows it, together with its reason.
    [Fact]
    public async Task Status_ShowsFailover_WhileItIsRunning()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(new PairPolicy { FailureThreshold = 1 });
        await TickAsync(machine);
        _main.Status = HealthStatus.Crashed;

        (PairState, HealthStatus?)? duringFailover = null;
        _fallback.OnStart = () => duringFailover = (machine.CurrentState, machine.LastMainHealth);

        // Act
        await TickAsync(machine);

        // Assert
        Assert.Equal((PairState.FallbackActive, HealthStatus.Crashed), duringFailover);
    }

    // [R]IGHT: Every change of the state is reported, so the log shows the course of an outage
    [Fact]
    public async Task StateChanges_AreReported()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(new PairPolicy { FailureThreshold = 2, RecoveryThreshold = 2 });

        // Act
        await FailOverAsync(machine);
        await TickUntilAsync(machine, PairState.Healthy);
        await TickAsync(machine, times: 5);

        // Assert
        Assert.Equal(
            [
                "The state has changed from Startup to Healthy.",
                "The state has changed from Healthy to Degraded.",
                "The state has changed from Degraded to FallbackActive.",
                "The state has changed from FallbackActive to Recovering.",
                "The state has changed from Recovering to Healthy."
            ],
            _stateChanges);
    }

    // [C]ROSS-CHECK: The change is reported before the failover begins. Otherwise, the log would have the wrong order.
    [Fact]
    public async Task StateChange_IsReportedBeforeFailover()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(new PairPolicy { FailureThreshold = 1 });
        string? lastChange = null;
        _fallback.OnStart = () => lastChange = _stateChanges.Last();
        _main.Status = HealthStatus.Crashed;

        // Act
        await TickAsync(machine);

        // Assert
        Assert.Equal("The state has changed from Degraded to FallbackActive.", lastChange);
    }

    // [R]IGHT: A snapshot never changes. Otherwise, its values could change while the API is reading them.
    [Fact]
    public async Task Snapshot_IsNotChangedLater()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(PairPolicy.Default);
        await TickAsync(machine);
        var snapshot = machine.Snapshot;
        _main.Status = HealthStatus.Crashed;

        // Act
        await TickAsync(machine);

        // Assert
        Assert.Equal(new PairSnapshot(PairState.Healthy, HealthStatus.Running, HealthStatus.Stopped), snapshot);
        Assert.Equal(new PairSnapshot(PairState.Degraded, HealthStatus.Crashed, HealthStatus.Stopped), machine.Snapshot);
    }
}
