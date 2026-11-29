using Microsoft.Extensions.Time.Testing;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Domain.StateMachine;

/// <summary>
/// Tests what happens when the fallback itself fails while it replaces the main service.
/// </summary>
public class PairStateMachineFallbackTests
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);

    private readonly FakeMonitorTarget _main = new(HealthStatus.Running);
    private readonly FakeMonitorTarget _fallback = new(HealthStatus.Stopped);
    private readonly FakeTimeProvider _time = new();
    private readonly List<string> _failures = [];
    private readonly List<string> _recoveries = [];
    private readonly List<string> _failedOperations = [];

    private async Task<PairStateMachine> CreateHealthyPairAsync(int failureThreshold = 3, int recoveryThreshold = 2)
    {
        var policy = new PairPolicy { FailureThreshold = failureThreshold, RecoveryThreshold = recoveryThreshold };
        var machine = new PairStateMachine("TestPair", _main, _fallback, policy, _time);
        machine.OnFallbackFailedAsync += (_, message) => { _failures.Add(message); return Task.CompletedTask; };
        machine.OnFallbackRecoveredAsync += (_, message) => { _recoveries.Add(message); return Task.CompletedTask; };
        machine.OnOperationFailedAsync += (_, message) => { _failedOperations.Add(message); return Task.CompletedTask; };
        await machine.FireAsync(PairTrigger.Initialized);
        return machine;
    }

    private TimeSpan Elapsed => _time.GetUtcNow() - _time.Start;

    /// <summary>
    /// Lets the main service fail until the fallback takes over.
    /// </summary>
    private async Task FailOverAsync(PairStateMachine machine)
    {
        _main.Status = HealthStatus.Crashed;

        for (var i = 0; i < 10 && machine.CurrentState != PairState.FallbackActive; i++)
            await TickAsync(machine);

        Assert.Equal(PairState.FallbackActive, machine.CurrentState);
    }

    private async Task TickAsync(PairStateMachine machine, int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            await machine.TickAsync(CancellationToken.None);
            _time.Advance(CheckInterval);
        }
    }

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
        var attempts = new List<double>();

        // Act
        while (Elapsed <= TimeSpan.FromSeconds(200))
        {
            var startsBefore = _fallback.Starts;
            var secondsSinceStart = Elapsed.TotalSeconds;
            await TickAsync(machine);
            if (_fallback.Starts > startsBefore)
                attempts.Add(secondsSinceStart);
        }

        // Assert
        Assert.Equal([0, 5, 10, 20, 40, 80, 140, 200], attempts);
        Assert.Single(_failures);
    }

    // [E]RROR: A fallback that fails later is reported once and started again
    [Theory]
    [InlineData(HealthStatus.Stopped)]
    [InlineData(HealthStatus.Paused)]
    [InlineData(HealthStatus.Crashed)]
    public async Task FailingFallback_IsReportedAndStartedAgain_AtFailureThreshold(HealthStatus failedStatus)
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
        Assert.Equal(2, _fallback.Starts);
        Assert.Equal(HealthStatus.Running, _fallback.Status);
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

    // [C]ROSS-CHECK: Failed checks from an earlier outage do not count in the next one
    [Fact]
    public async Task NextFailover_DoesNotCountEarlierFallbackFailures()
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
        _fallback.StatusAfterStart = HealthStatus.Crashed;
        await FailOverAsync(machine);
        await TickAsync(machine); // Only the first failed check in this outage

        // Assert
        Assert.Empty(_failures);
        Assert.Equal(2, _fallback.Starts); // One start per failover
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
