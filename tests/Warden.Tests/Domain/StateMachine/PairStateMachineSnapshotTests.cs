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

    // [B]OUNDARY: Before the first check, nothing is known about the pair. It must not look healthy.
    [Fact]
    public void Snapshot_IsEmpty_BeforeFirstCheck()
    {
        // Act
        var machine = CreateNewPair(PairPolicy.Default);

        // Assert
        Assert.Equal(new PairSnapshot(PairState.Startup, _time.Start, null, null, null), machine.Snapshot);
    }

    // [R]IGHT: The first result decides about the state. A failed check never makes the pair healthy, not even for a moment.
    [Theory]
    [InlineData(HealthStatus.Running, "The state has changed from Startup to Healthy.")]
    [InlineData(HealthStatus.Crashed, "The state has changed from Startup to Degraded.")]
    [InlineData(HealthStatus.Stopped, "The state has changed from Startup to Degraded.")]
    public async Task FirstCheck_LeavesStartup(HealthStatus status, string expected)
    {
        // Arrange
        _main.Status = status;
        var machine = CreateNewPair(PairPolicy.Default);

        // Act
        await TickAsync(machine);

        // Assert
        Assert.Equal([expected], _stateChanges);
    }

    // [B]OUNDARY: With a threshold of 1, a failed first check is enough for a failover
    [Fact]
    public async Task FirstCheck_LeadsToFailover_WhenThresholdIsOne()
    {
        // Arrange
        _main.Status = HealthStatus.Crashed;
        var machine = CreateNewPair(new PairPolicy { FailureThreshold = 1 });

        // Act
        await TickAsync(machine);

        // Assert
        Assert.Equal(PairState.FallbackActive, machine.CurrentState);
        Assert.Equal(1, _fallback.Starts);
    }

    // [B]OUNDARY: After a restart of the server, the main service may still be starting. Until there is a result,
    // the state is unknown. If it takes too long, this counts as failed.
    [Fact]
    public async Task Startup_Lasts_WhileMainIsStarting()
    {
        // Arrange
        _main.Status = HealthStatus.StartPending;
        var machine = CreateNewPair(new PairPolicy { PendingTimeout = TimeSpan.FromSeconds(60) });

        // Act & Assert
        await TickAsync(machine, times: 12); // 0 to 55 seconds
        Assert.Equal((PairState.Startup, HealthStatus.StartPending), (machine.CurrentState, machine.LastMainHealth));

        await TickAsync(machine); // 60 seconds
        Assert.Equal(PairState.Degraded, machine.CurrentState);
    }

    // [C]ROSS-CHECK: After a restart of Warden, a fallback that is still running is stopped just as fast as at other times
    [Fact]
    public async Task FirstCheck_StopsRunningFallback_WhenRecoveryThresholdIsOne()
    {
        // Arrange
        _fallback.Status = HealthStatus.Running;
        var machine = CreateNewPair(new PairPolicy { RecoveryThreshold = 1 });

        // Act
        await TickAsync(machine);

        // Assert
        Assert.Equal((1, HealthStatus.Stopped), (_fallback.Stops, _fallback.Status));
    }

    // [R]IGHT: Without a fallback, nothing can be active. The state shows that the service is down, and there is no health value.
    [Fact]
    public async Task State_IsMainDown_WithoutFallback()
    {
        // Arrange
        (_fallback.IsNone, _fallback.IsObserveOnly, _fallback.Status) = (true, true, HealthStatus.Running);
        _main.StatusAfterStart = HealthStatus.Crashed;
        var machine = CreateNewPair(new PairPolicy { FailureThreshold = 2 });
        await TickAsync(machine);
        Assert.Equal((PairState.Healthy, HealthStatus.Running, null), (machine.CurrentState, machine.LastMainHealth, machine.LastFallbackHealth));

        // Act
        _main.Status = HealthStatus.Crashed;
        await TickUntilAsync(machine, PairState.MainDown);
        await TickUntilAsync(machine, PairState.Recovering);
        await TickUntilAsync(machine, PairState.MainDown); // The service is still not healthy
        _main.StatusAfterStart = HealthStatus.Running;
        await TickUntilAsync(machine, PairState.Healthy);

        // Assert
        Assert.DoesNotContain(_stateChanges, change => change.Contains("FallbackActive"));
        Assert.Null(machine.LastFallbackHealth);
        Assert.StartsWith("The main service for TestPair failed. There is no fallback. ", Assert.Single(_crashes));
    }

    // [I]NVERSE: A URL that Warden can only check may still be a working fallback, so its health is shown
    [Fact]
    public async Task State_IsFallbackActive_WhenFallbackCanOnlyBeChecked()
    {
        // Arrange
        (_fallback.IsObserveOnly, _fallback.Status) = (true, HealthStatus.Running);
        var machine = await CreateHealthyPairAsync(PairPolicy.Default);

        // Act
        await FailOverAsync(machine);

        // Assert
        Assert.Equal(HealthStatus.Running, machine.LastFallbackHealth);
        Assert.StartsWith("The main service for TestPair failed. There is no fallback that Warden can start. ", Assert.Single(_crashes));
    }

    // [R]IGHT: The times show how long an outage has lasted and whether the values are up to date
    [Fact]
    public async Task Times_ShowLastChangeAndLastCheck()
    {
        // Arrange
        var machine = CreateNewPair(new PairPolicy { FailureThreshold = 3 });
        var start = _time.Start;

        (double StateChangedAt, double? LastCheckedAt) GetSeconds()
            => ((machine.Snapshot.StateChangedAt - start).TotalSeconds, (machine.Snapshot.LastCheckedAt - start)?.TotalSeconds);

        // Act & Assert
        await TickAsync(machine, times: 4); // 0 to 15 seconds
        Assert.Equal((0, 15), GetSeconds());

        _main.Status = HealthStatus.Crashed;
        await TickAsync(machine, times: 2); // 20 and 25 seconds: Degraded
        Assert.Equal((20, 25), GetSeconds());

        await TickAsync(machine); // 30 seconds: failover
        Assert.Equal((30, 30), GetSeconds());

        await TickAsync(machine); // 35 seconds: FallbackActive
        Assert.Equal((30, 35), GetSeconds());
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
        var start = _time.Start;
        Assert.Equal(new PairSnapshot(PairState.Healthy, start, HealthStatus.Running, HealthStatus.Stopped, start), snapshot);
        Assert.Equal(new PairSnapshot(PairState.Degraded, start.AddSeconds(5), HealthStatus.Crashed, HealthStatus.Stopped, start.AddSeconds(5)), machine.Snapshot);
    }
}
