using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;

namespace Warden.Tests.Domain.StateMachine;

/// <summary>
/// Tests targets that are changing their status, for example while starting. This is normal, but must not last forever.
/// </summary>
public class PairStateMachinePendingTests : PairSimulation
{
    private static readonly PairPolicy Policy = new()
    {
        FailureThreshold = 3,
        RecoveryThreshold = 2,
        PendingTimeout = TimeSpan.FromSeconds(60),
        AutomaticRecovery = false
    };

    // [B]OUNDARY: After exactly 60 seconds, the checks count as failed, and the third failed check causes the failover
    [Theory]
    [InlineData(HealthStatus.StartPending)]
    [InlineData(HealthStatus.StopPending)]
    [InlineData(HealthStatus.PausePending)]
    [InlineData(HealthStatus.ContinuePending)]
    public async Task HangingMainService_FailsOver_AfterPendingTimeout(HealthStatus pendingStatus)
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        _main.Status = pendingStatus;

        // Act
        await TickAsync(machine, times: 12); // Checks from 0 to 55 seconds
        var stateBeforeTimeout = machine.CurrentState;
        await TickAsync(machine, times: 2); // At 60 and 65 seconds
        var stateBelowThreshold = machine.CurrentState;
        await TickAsync(machine); // At 70 seconds

        // Assert
        Assert.Equal(PairState.Healthy, stateBeforeTimeout);
        Assert.Equal(PairState.Degraded, stateBelowThreshold);
        Assert.Equal(PairState.FallbackActive, machine.CurrentState);
        Assert.Equal((1, 1), (_main.Stops, _fallback.Starts));
    }

    // [I]NVERSE: After each completed change, the time starts again
    [Fact]
    public async Task CompletedStatusChanges_AreNoFailures()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);

        for (var i = 0; i < 5; i++)
        {
            // Act
            _main.Status = HealthStatus.StartPending;
            await TickAsync(machine, times: 12);
            _main.Status = HealthStatus.Running;
            await TickAsync(machine);

            // Assert
            Assert.Equal(PairState.Healthy, machine.CurrentState);
        }
    }

    // [B]OUNDARY: A service that jumps between different changes hangs as well
    [Fact]
    public async Task AlternatingStatusChanges_CountAsOne()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);

        // Act
        for (var i = 0; i < 15; i++)
        {
            _main.Status = i % 2 == 0 ? HealthStatus.StopPending : HealthStatus.StartPending;
            await TickAsync(machine);
        }

        // Assert
        Assert.Equal(PairState.FallbackActive, machine.CurrentState);
    }

    // [B]OUNDARY: A crashing service must not avoid the failover by starting again after each crash
    [Fact]
    public async Task StatusChange_DoesNotResetFailedChecks()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);

        // Act
        foreach (var status in new[] { HealthStatus.Crashed, HealthStatus.StartPending, HealthStatus.Crashed, HealthStatus.StartPending, HealthStatus.Crashed })
        {
            _main.Status = status;
            await TickAsync(machine);
        }

        // Assert
        Assert.Equal(PairState.FallbackActive, machine.CurrentState);
    }

    // [I]NVERSE: A service that restarts during the recovery is not stable
    [Fact]
    public async Task StatusChange_ResetsSuccessfulChecks()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        await FailOverAsync(machine);
        _main.Status = HealthStatus.Running;
        await TickAsync(machine, times: 2); // Go to Recovering, first successful check there

        // Act
        _main.Status = HealthStatus.StartPending;
        await TickAsync(machine);
        _main.Status = HealthStatus.Running;
        await TickAsync(machine);
        var stateAfterFirstSuccess = machine.CurrentState;
        await TickAsync(machine);

        // Assert
        Assert.Equal(PairState.Recovering, stateAfterFirstSuccess);
        Assert.Equal(PairState.Healthy, machine.CurrentState);
    }

    // [E]RROR: A fallback that hangs while starting does not replace the main service
    [Fact]
    public async Task HangingFallback_IsReported_AfterPendingTimeout()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Policy);
        _fallback.StatusAfterStart = HealthStatus.StartPending;
        await FailOverAsync(machine);

        // Act
        await TickAsync(machine, times: 14); // Timeout after 60 seconds, then two failed checks
        var failuresBelowThreshold = _failures.Count;
        await TickAsync(machine);

        // Assert
        Assert.Equal(0, failuresBelowThreshold);
        Assert.Contains("(status: StartPending)", Assert.Single(_failures));
    }
}
