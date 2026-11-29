using Moq;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;

namespace Warden.Tests.Domain.StateMachine;

public class PairStateMachineTests
{
    private readonly Mock<IMonitorTarget> _mainTargetMock;
    private readonly Mock<IMonitorTarget> _fallbackTargetMock;
    private readonly PairStateMachine _sut; // System Under Test

    public PairStateMachineTests()
    {
        _mainTargetMock = new Mock<IMonitorTarget>();
        _fallbackTargetMock = new Mock<IMonitorTarget>();
        _sut = CreateMachine(failureThreshold: 1, recoveryThreshold: 1); // Every check leads to a transition
    }

    private PairStateMachine CreateMachine(int failureThreshold, int recoveryThreshold)
        => new("TestPair", _mainTargetMock.Object, _fallbackTargetMock.Object,
            new PairPolicy { FailureThreshold = failureThreshold, RecoveryThreshold = recoveryThreshold });

    /// <summary>
    /// Performs one tick for every given health status of the main target.
    /// </summary>
    private async Task TickAsync(PairStateMachine machine, params HealthStatus[] mainStatuses)
    {
        foreach (var status in mainStatuses)
        {
            _mainTargetMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(status);
            await machine.TickAsync(CancellationToken.None);
        }
    }

    // [R]IGHT: Happy Path
    [Fact]
    public async Task TickAsync_WhenMainIsRunning_TransitionsToHealthy()
    {
        // Arrange
        await _sut.FireAsync(PairTrigger.Initialized); // Go to Healthy
        _mainTargetMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(HealthStatus.Running);
        _fallbackTargetMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(HealthStatus.Stopped);

        // Act
        await _sut.TickAsync(CancellationToken.None);

        // Assert
        Assert.Equal(PairState.Healthy, _sut.CurrentState);
    }

    // [E]RROR: A transition that is not allowed would be a bug in Warden. It must not be ignored, and the state must not change.
    [Theory]
    [InlineData(PairTrigger.HealthCheckOk)]
    [InlineData(PairTrigger.RecoveryConfirmed)]
    public async Task FireAsync_Throws_WhenTransitionIsNotAllowed(PairTrigger trigger)
    {
        // Act
        await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.FireAsync(trigger));

        // Assert
        Assert.Equal(PairState.Startup, _sut.CurrentState);
    }

    // [C]ROSS-CHECK: State is updated correctly
    [Fact]
    public async Task TickAsync_UpdatesLastHealthProperties()
    {
        // Arrange
        _mainTargetMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(HealthStatus.Paused);
        _fallbackTargetMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(HealthStatus.Running);

        // Act
        await _sut.TickAsync(CancellationToken.None);

        // Assert
        Assert.Equal(HealthStatus.Paused, _sut.LastMainHealth);
        Assert.Equal(HealthStatus.Running, _sut.LastFallbackHealth);
    }

    // [I]NVERSE: Crash -> FallbackActive
    [Fact]
    public async Task TickAsync_WhenMainCrashes_TransitionsToFallbackActive_AndStartsFallback()
    {
        // Arrange
        await _sut.FireAsync(PairTrigger.Initialized); // Go to Healthy
        _mainTargetMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(HealthStatus.Crashed);

        bool crashEventFired = false;
        _sut.OnMainServiceCrashedAsync += (sender, msg) => { crashEventFired = true; return Task.CompletedTask; };

        // Act
        await _sut.TickAsync(CancellationToken.None);

        // Assert
        Assert.Equal(PairState.FallbackActive, _sut.CurrentState);
        Assert.True(crashEventFired, "Crash event should have been fired.");
        _mainTargetMock.Verify(m => m.StopAsync(It.IsAny<CancellationToken>()), Times.Once, "Main target should be stopped on crash.");
        _fallbackTargetMock.Verify(m => m.StartAsync(It.IsAny<CancellationToken>()), Times.Once, "Fallback target should be started on crash.");
    }

    // [I]NVERSE: Recovering -> Healthy
    [Fact]
    public async Task TickAsync_WhenMainRecovers_TransitionsThroughRecoveringToHealthy()
    {
        // Arrange
        await _sut.FireAsync(PairTrigger.Initialized); // Go to Healthy
        await _sut.FireAsync(PairTrigger.HealthCheckFailed); // Go to Degraded
        await _sut.FireAsync(PairTrigger.DegradedThresholdReached); // Go to FallbackActive

        // Setup: Main reports Running to trigger transition to Recovering
        _mainTargetMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(HealthStatus.Running);

        bool recoverEventFired = false;
        _sut.OnMainServiceRecoveredAsync += (sender, msg) => { recoverEventFired = true; return Task.CompletedTask; };

        // Act 1: First tick, should go to Recovering
        await _sut.TickAsync(CancellationToken.None);
        Assert.Equal(PairState.Recovering, _sut.CurrentState);
        _mainTargetMock.Verify(m => m.StartAsync(It.IsAny<CancellationToken>()), Times.Never, "Main is already running and must not be started again.");

        // Act 2: Second tick, should go to Healthy and stop fallback
        await _sut.TickAsync(CancellationToken.None);

        // Assert
        Assert.Equal(PairState.Healthy, _sut.CurrentState);
        Assert.True(recoverEventFired, "Recover event should have been fired.");
        _fallbackTargetMock.Verify(m => m.StopAsync(It.IsAny<CancellationToken>()), Times.Once, "Fallback target should be stopped once Healthy.");
    }

    // [R]IGHT: Every failed status leads to a failover
    [Theory]
    [InlineData(HealthStatus.Stopped)]
    [InlineData(HealthStatus.Paused)]
    [InlineData(HealthStatus.Crashed)]
    public async Task TickAsync_FailsOver_ForEveryFailedStatus(HealthStatus failedStatus)
    {
        // Arrange
        await _sut.FireAsync(PairTrigger.Initialized); // Go to Healthy

        // Act
        await TickAsync(_sut, failedStatus);

        // Assert
        Assert.Equal(PairState.FallbackActive, _sut.CurrentState);
    }

    // [B]OUNDARY: One failure below the threshold only degrades the pair, nothing is switched or reported
    [Fact]
    public async Task TickAsync_BelowFailureThreshold_OnlyDegradesPair()
    {
        // Arrange
        var sut = CreateMachine(failureThreshold: 3, recoveryThreshold: 1);
        await sut.FireAsync(PairTrigger.Initialized);
        var alerts = 0;
        sut.OnMainServiceCrashedAsync += (_, _) => { alerts++; return Task.CompletedTask; };

        // Act
        await TickAsync(sut, HealthStatus.Crashed, HealthStatus.Crashed);

        // Assert
        Assert.Equal(PairState.Degraded, sut.CurrentState);
        Assert.Equal(0, alerts);
        _mainTargetMock.Verify(m => m.StopAsync(It.IsAny<CancellationToken>()), Times.Never);
        _fallbackTargetMock.Verify(m => m.StartAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    // [B]OUNDARY: Exactly at the threshold the pair fails over, further failures change nothing
    [Fact]
    public async Task TickAsync_AtFailureThreshold_FailsOverExactlyOnce()
    {
        // Arrange
        var sut = CreateMachine(failureThreshold: 3, recoveryThreshold: 1);
        await sut.FireAsync(PairTrigger.Initialized);
        _fallbackTargetMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(HealthStatus.Running);
        var alerts = 0;
        sut.OnMainServiceCrashedAsync += (_, _) => { alerts++; return Task.CompletedTask; };

        // Act
        await TickAsync(sut, HealthStatus.Crashed, HealthStatus.Stopped, HealthStatus.Crashed);
        var stateAtThreshold = sut.CurrentState;
        await TickAsync(sut, HealthStatus.Stopped, HealthStatus.Stopped);

        // Assert
        Assert.Equal(PairState.FallbackActive, stateAtThreshold);
        Assert.Equal(PairState.FallbackActive, sut.CurrentState);
        Assert.Equal(1, alerts);
        _mainTargetMock.Verify(m => m.StopAsync(It.IsAny<CancellationToken>()), Times.Once);
        _fallbackTargetMock.Verify(m => m.StartAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    // [I]NVERSE: A successful check resets the count. Returning from Degraded is not a recovery.
    [Fact]
    public async Task TickAsync_SuccessfulCheckInDegraded_ResetsCountWithoutRecoveryActions()
    {
        // Arrange
        var sut = CreateMachine(failureThreshold: 3, recoveryThreshold: 1);
        await sut.FireAsync(PairTrigger.Initialized);
        var recoveries = 0;
        sut.OnMainServiceRecoveredAsync += (_, _) => { recoveries++; return Task.CompletedTask; };

        // Act
        await TickAsync(sut, HealthStatus.Crashed, HealthStatus.Crashed, HealthStatus.Running);
        var stateAfterSuccess = sut.CurrentState;
        await TickAsync(sut, HealthStatus.Crashed, HealthStatus.Crashed);

        // Assert
        Assert.Equal(PairState.Healthy, stateAfterSuccess);
        Assert.Equal(PairState.Degraded, sut.CurrentState);
        Assert.Equal(0, recoveries);
        _fallbackTargetMock.Verify(m => m.StopAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    // [B]OUNDARY: The fallback keeps running until enough checks in a row were successful
    [Fact]
    public async Task TickAsync_InRecovering_WaitsForRecoveryThreshold()
    {
        // Arrange
        var sut = CreateMachine(failureThreshold: 1, recoveryThreshold: 2);
        await sut.FireAsync(PairTrigger.Initialized);
        await TickAsync(sut, HealthStatus.Crashed); // Go to FallbackActive

        // Act
        await TickAsync(sut, HealthStatus.Running, HealthStatus.Running); // Go to Recovering, first successful check there
        var stateBelowThreshold = sut.CurrentState;
        _fallbackTargetMock.Verify(m => m.StopAsync(It.IsAny<CancellationToken>()), Times.Never);
        await TickAsync(sut, HealthStatus.Running);

        // Assert
        Assert.Equal(PairState.Recovering, stateBelowThreshold);
        Assert.Equal(PairState.Healthy, sut.CurrentState);
        _fallbackTargetMock.Verify(m => m.StopAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    // [I]NVERSE: One failure in Recovering is enough to go back, the fallback was never stopped
    [Fact]
    public async Task TickAsync_FailureInRecovering_ReturnsToFallbackAndRestartsCount()
    {
        // Arrange
        var sut = CreateMachine(failureThreshold: 3, recoveryThreshold: 2);
        await sut.FireAsync(PairTrigger.Initialized);
        await TickAsync(sut, HealthStatus.Crashed, HealthStatus.Crashed, HealthStatus.Crashed); // Go to FallbackActive

        // Act
        await TickAsync(sut, HealthStatus.Running, HealthStatus.Running, HealthStatus.Crashed);
        var stateAfterFailure = sut.CurrentState;
        await TickAsync(sut, HealthStatus.Running, HealthStatus.Running); // Go to Recovering, first successful check there

        // Assert
        Assert.Equal(PairState.FallbackActive, stateAfterFailure);
        Assert.Equal(PairState.Recovering, sut.CurrentState);
        _fallbackTargetMock.Verify(m => m.StopAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    // [E]RROR: If stopping the fallback fails after a recovery, this is reported
    [Fact]
    public async Task TickAsync_WhenFallbackStopFailsAfterRecovery_ReportsFailure()
    {
        // Arrange
        await _sut.FireAsync(PairTrigger.Initialized);
        _fallbackTargetMock.Setup(m => m.StopAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new Exception("access denied"));
        var messages = new List<string>();
        _sut.OnOperationFailedAsync += (_, message) => { messages.Add(message); return Task.CompletedTask; };

        // Act
        await TickAsync(_sut, HealthStatus.Crashed, HealthStatus.Running, HealthStatus.Running);

        // Assert
        Assert.Equal(PairState.Healthy, _sut.CurrentState);
        Assert.Contains(messages, m => m.Contains("Failed to stop fallback") && m.Contains("access denied"));
    }

    public static TheoryData<PairPolicy> InvalidPolicies => new()
    {
        new PairPolicy { FailureThreshold = 0 },
        new PairPolicy { FailureThreshold = -1 },
        new PairPolicy { RecoveryThreshold = 0 },
        new PairPolicy { RecoveryThreshold = -1 },
        new PairPolicy { PendingTimeout = TimeSpan.Zero },
        new PairPolicy { PendingTimeout = TimeSpan.FromSeconds(-1) },
        new PairPolicy { RecoveryDelay = TimeSpan.Zero },
        new PairPolicy { RecoveryDelay = TimeSpan.FromSeconds(-1) }
    };

    // [B]OUNDARY: Thresholds below 1 and times without a duration make no sense
    [Theory]
    [MemberData(nameof(InvalidPolicies), DisableDiscoveryEnumeration = true)]
    public void Constructor_Throws_WhenPolicyIsInvalid(PairPolicy policy)
    {
        // Act & Assert
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new PairStateMachine("TestPair", _mainTargetMock.Object, _fallbackTargetMock.Object, policy));
    }

    // [E]RROR: A check that throws counts as failed, so a faulty monitor cannot block the failover
    [Fact]
    public async Task TickAsync_WhenMainCheckThrows_CountsAsFailedCheck()
    {
        // Arrange
        var sut = CreateMachine(failureThreshold: 2, recoveryThreshold: 1);
        await sut.FireAsync(PairTrigger.Initialized);
        _mainTargetMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new Exception("no such container"));
        var messages = new List<string>();
        sut.OnOperationFailedAsync += (_, message) => { messages.Add(message); return Task.CompletedTask; };

        // Act
        await sut.TickAsync(CancellationToken.None);
        var stateAfterFirstCheck = sut.CurrentState;
        await sut.TickAsync(CancellationToken.None);

        // Assert
        Assert.Equal(PairState.Degraded, stateAfterFirstCheck);
        Assert.Equal(PairState.FallbackActive, sut.CurrentState);
        Assert.Equal(HealthStatus.Crashed, sut.LastMainHealth);
        Assert.All(messages, m => Assert.Contains("main target for 'TestPair' failed: no such container", m));
        Assert.Equal(2, messages.Count);
        _fallbackTargetMock.Verify(m => m.StartAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    // [E]RROR: An error in the check of the fallback must not hide a failure of the main target
    [Fact]
    public async Task TickAsync_WhenFallbackCheckThrows_StillFailsOver()
    {
        // Arrange
        await _sut.FireAsync(PairTrigger.Initialized);
        _fallbackTargetMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new Exception("daemon offline"));
        var messages = new List<string>();
        _sut.OnOperationFailedAsync += (_, message) => { messages.Add(message); return Task.CompletedTask; };

        // Act
        await TickAsync(_sut, HealthStatus.Crashed);

        // Assert
        Assert.Equal(PairState.FallbackActive, _sut.CurrentState);
        Assert.Equal(HealthStatus.Crashed, _sut.LastFallbackHealth);
        Assert.Contains("fallback target for 'TestPair' failed: daemon offline", Assert.Single(messages));
        _fallbackTargetMock.Verify(m => m.StartAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    // [C]ROSS-CHECK: Switching comes first, notifications must not delay it
    [Fact]
    public async Task Failover_NotifiesAfterSwitching()
    {
        // Arrange
        await _sut.FireAsync(PairTrigger.Initialized);
        var steps = new List<string>();
        _mainTargetMock.Setup(m => m.StopAsync(It.IsAny<CancellationToken>())).Callback(() => steps.Add("stop main")).Returns(Task.CompletedTask);
        _fallbackTargetMock.Setup(m => m.StartAsync(It.IsAny<CancellationToken>())).Callback(() => steps.Add("start fallback")).Returns(Task.CompletedTask);
        _sut.OnMainServiceCrashedAsync += (_, _) => { steps.Add("notify"); return Task.CompletedTask; };

        // Act
        await TickAsync(_sut, HealthStatus.Crashed);

        // Assert
        Assert.Equal(["stop main", "start fallback", "notify"], steps);
    }

    // [C]ROSS-CHECK: After a recovery, the fallback is stopped before the notification
    [Fact]
    public async Task Recovery_NotifiesAfterSwitching()
    {
        // Arrange
        await _sut.FireAsync(PairTrigger.Initialized);
        var steps = new List<string>();
        _fallbackTargetMock.Setup(m => m.StopAsync(It.IsAny<CancellationToken>())).Callback(() => steps.Add("stop fallback")).Returns(Task.CompletedTask);
        _sut.OnMainServiceRecoveredAsync += (_, _) => { steps.Add("notify"); return Task.CompletedTask; };

        // Act
        await TickAsync(_sut, HealthStatus.Crashed, HealthStatus.Running, HealthStatus.Running);

        // Assert
        Assert.Equal(["stop fallback", "notify"], steps);
    }

    // [E]RROR: A failing handler affects neither the failover nor the other handlers, and it is reported
    [Fact]
    public async Task FailingHandler_AffectsNeitherFailoverNorOtherHandlers()
    {
        // Arrange
        await _sut.FireAsync(PairTrigger.Initialized);
        var otherHandlerCalled = false;
        var failedOperations = new List<string>();
        _sut.OnMainServiceCrashedAsync += (_, _) => throw new InvalidOperationException("handler bug");
        _sut.OnMainServiceCrashedAsync += (_, _) => { otherHandlerCalled = true; return Task.CompletedTask; };
        _sut.OnOperationFailedAsync += (_, message) => { failedOperations.Add(message); return Task.CompletedTask; };

        // Act
        await TickAsync(_sut, HealthStatus.Crashed);

        // Assert
        Assert.Equal(PairState.FallbackActive, _sut.CurrentState);
        Assert.True(otherHandlerCalled);
        Assert.Contains("handler bug", Assert.Single(failedOperations));
        _mainTargetMock.Verify(m => m.StopAsync(It.IsAny<CancellationToken>()), Times.Once);
        _fallbackTargetMock.Verify(m => m.StartAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    // [E]RROR: Even if the handler that reports failed operations fails itself, the failover continues
    [Fact]
    public async Task FailingOperationFailedHandler_DoesNotStopFailover()
    {
        // Arrange
        await _sut.FireAsync(PairTrigger.Initialized);
        _mainTargetMock.Setup(m => m.StopAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new Exception("stop failed"));
        _sut.OnOperationFailedAsync += (_, _) => throw new InvalidOperationException("handler bug");

        // Act
        await TickAsync(_sut, HealthStatus.Crashed);

        // Assert
        _fallbackTargetMock.Verify(m => m.StartAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    // [R]IGHT: All handlers are awaited, not only the last one
    [Fact]
    public async Task AllHandlers_AreAwaitedInOrder()
    {
        // Arrange
        await _sut.FireAsync(PairTrigger.Initialized);
        var finished = new List<string>();
        _sut.OnMainServiceCrashedAsync += async (_, _) => { await Task.Delay(50); finished.Add("slow handler"); };
        _sut.OnMainServiceCrashedAsync += (_, _) => { finished.Add("fast handler"); return Task.CompletedTask; };

        // Act
        await TickAsync(_sut, HealthStatus.Crashed);

        // Assert
        Assert.Equal(["slow handler", "fast handler"], finished);
    }

    // [E]RROR: If Warden is stopped during the checks, their results must never cause a failover
    [Fact]
    public async Task TickAsync_WhenCancelledDuringChecks_ThrowsAndDoesNotFailOver()
    {
        // Arrange
        await _sut.FireAsync(PairTrigger.Initialized); // Go to Healthy
        using var cts = new CancellationTokenSource();
        _mainTargetMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .Callback(cts.Cancel)
            .ReturnsAsync(HealthStatus.Crashed);

        // Act & Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sut.TickAsync(cts.Token));

        Assert.Equal(PairState.Healthy, _sut.CurrentState);
        _mainTargetMock.Verify(m => m.StopAsync(It.IsAny<CancellationToken>()), Times.Never);
        _fallbackTargetMock.Verify(m => m.StartAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    // [E]RROR CONDITIONS / [B]OUNDARY
    [Fact]
    public async Task FallbackActive_WhenMainStopThrows_StillStartsFallbackAndFiresFailureEvent()
    {
        // Arrange
        await _sut.FireAsync(PairTrigger.Initialized); // Go to Healthy
        _mainTargetMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(HealthStatus.Crashed);
        _mainTargetMock.Setup(m => m.StopAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new Exception("Docker timeout"));

        bool errorEventFired = false;
        _sut.OnOperationFailedAsync += (sender, msg) => { errorEventFired = true; return Task.CompletedTask; };

        // Act
        await _sut.TickAsync(CancellationToken.None);

        // Assert
        Assert.Equal(PairState.FallbackActive, _sut.CurrentState);
        Assert.True(errorEventFired, "Operation failed event should have been fired because StopAsync threw.");
        _fallbackTargetMock.Verify(m => m.StartAsync(It.IsAny<CancellationToken>()), Times.Once, "Fallback MUST be started even if stopping the main target failed.");
    }
}
