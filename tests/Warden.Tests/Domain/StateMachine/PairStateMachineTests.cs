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
        _sut = new PairStateMachine("TestPair", _mainTargetMock.Object, _fallbackTargetMock.Object);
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
        await _sut.FireAsync(PairTrigger.MainCrashed); // Force to FallbackActive

        // Setup: Main reports Running to trigger transition to Recovering
        _mainTargetMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(HealthStatus.Running);

        bool recoverEventFired = false;
        _sut.OnMainServiceRecoveredAsync += (sender, msg) => { recoverEventFired = true; return Task.CompletedTask; };

        // Act 1: First tick, should go to Recovering
        await _sut.TickAsync(CancellationToken.None);
        Assert.Equal(PairState.Recovering, _sut.CurrentState);
        _mainTargetMock.Verify(m => m.StartAsync(It.IsAny<CancellationToken>()), Times.Once, "Main should be started when entering Recovering state.");

        // Act 2: Second tick, should go to Healthy and stop fallback
        await _sut.TickAsync(CancellationToken.None);

        // Assert
        Assert.Equal(PairState.Healthy, _sut.CurrentState);
        Assert.True(recoverEventFired, "Recover event should have been fired.");
        _fallbackTargetMock.Verify(m => m.StopAsync(It.IsAny<CancellationToken>()), Times.Once, "Fallback target should be stopped once Healthy.");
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
