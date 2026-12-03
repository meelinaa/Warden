using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;
using Warden.Infrastructure.Monitoring.Targets;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Application.Monitoring;

public class WorkerTests : MonitoringTests
{
    private readonly CapturingLogger<Worker> _workerLogger = new();
    private readonly Worker _sut;

    public WorkerTests()
    {
        _sut = new Worker(Options.Create(_settings), CreateFactory(), _workerLogger);
    }

    // [R]IGHT: The worker monitors the pair until it is stopped
    [Fact]
    public async Task ExecuteAsync_StartsLoopsAndRegistersPairs()
    {
        // Arrange
        UseTargets(new FakeMonitorTarget(HealthStatus.Running), new FakeMonitorTarget(HealthStatus.Stopped));

        // Act
        await _sut.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => Snapshot?.LastCheckedAt is not null);
        await _sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(PairState.Healthy, Snapshot?.State);
        Assert.True(_sut.ExecuteTask!.IsCompletedSuccessfully);
    }

    // [R]IGHT: All pairs are monitored at the same time. A check that takes long must not delay the other pairs.
    [Fact]
    public async Task ExecuteAsync_MonitorsAllPairsAtTheSameTime()
    {
        // Arrange: The check of the first pair never ends
        var slowPair = new MonitorPairConfig { Name = "SlowPair" };
        _settings.MonitorPairs.Insert(0, slowPair);
        var slowMock = new Mock<IMonitorTarget>();
        slowMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken ct) => Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => HealthStatus.Running, ct));
        _targetFactoryMock.Setup(f => f.Create(slowPair.Main)).Returns(slowMock.Object);
        _targetFactoryMock.Setup(f => f.Create(slowPair.Fallback)).Returns(new NoOpMonitor());
        UseTargets(new FakeMonitorTarget(HealthStatus.Running), new NoOpMonitor());

        // Act
        await _sut.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => Snapshot?.LastCheckedAt is not null);
        await _sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(PairState.Healthy, Snapshot?.State);
        Assert.Null(_pairManager.Get("SlowPair")?.Snapshot.LastCheckedAt);
    }

    // [E]RROR: Stopping Warden while a health check is running must not stop a healthy service
    [Fact]
    public async Task StopAsync_DuringHealthCheck_DoesNotTriggerFailover()
    {
        // Arrange: The main container is running and its health check is still waiting for an answer
        var containersMock = new Mock<IContainerOperations>();
        containersMock
            .Setup(c => c.InspectContainerAsync("main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerInspectResponse { State = new ContainerState { Status = "running" } });
        var dockerClient = Mock.Of<IDockerClient>(c => c.Containers == containersMock.Object);
        var handler = new HangingHttpHandler();
        var main = new DockerServiceMonitor(dockerClient, "main", "http://test.local/health", NullLogger<DockerServiceMonitor>.Instance, new HttpClient(handler));
        var fallback = new FakeMonitorTarget(HealthStatus.Stopped);
        UseTargets(main, fallback);

        // Act
        await _sut.StartAsync(CancellationToken.None);
        await handler.WaitForRequestAsync();
        await _sut.StopAsync(CancellationToken.None);

        // Assert
        containersMock.Verify(c => c.StopContainerAsync(It.IsAny<string>(), It.IsAny<ContainerStopParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(0, fallback.Starts);
        Assert.Equal(PairState.Startup, Snapshot?.State); // The first check has no result.
        Assert.DoesNotContain(_logger.Entries, e => e.Level >= LogLevel.Error);
        Assert.DoesNotContain(_workerLogger.Entries, e => e.Level >= LogLevel.Error);
    }

    // [E]RROR: If Warden is stopped during a failover, the failover is completed. Otherwise, no service would be running.
    [Fact]
    public async Task StopAsync_DuringFailover_CompletesFailover()
    {
        // Arrange: Stopping the main service takes until the test allows it
        var stopRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mainStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mainMock = new Mock<IMonitorTarget>();
        mainMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(HealthStatus.Crashed);
        mainMock.Setup(m => m.StopAsync(It.IsAny<CancellationToken>()))
            .Returns(() => { stopRequested.TrySetResult(); return mainStopped.Task; });
        var fallback = new FakeMonitorTarget(HealthStatus.Stopped);
        UseTargets(mainMock.Object, fallback);
        _pair.FailureThreshold = 1;

        // Act
        await _sut.StartAsync(CancellationToken.None);
        await stopRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopTask = _sut.StopAsync(CancellationToken.None);
        var (stoppedDuringFailover, startsDuringStop) = (stopTask.IsCompleted, fallback.Starts);
        mainStopped.SetResult();
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal((false, 0), (stoppedDuringFailover, startsDuringStop));
        Assert.Equal((1, HealthStatus.Running), (fallback.Starts, fallback.Status));
        mainMock.Verify(m => m.StopAsync(It.Is<CancellationToken>(ct => !ct.CanBeCanceled)), Times.Once);
    }

    // [B]OUNDARY: Without pairs, Warden is running but monitors nothing. This must not go unnoticed.
    [Fact]
    public async Task ExecuteAsync_LogsWarning_WhenNoPairsAreConfigured()
    {
        // Arrange
        _settings.MonitorPairs.Clear();

        // Act
        await _sut.StartAsync(CancellationToken.None);
        await _sut.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Contains("No pairs are configured", Assert.Single(_workerLogger.Entries, e => e.Level == LogLevel.Warning).Message);
    }

    // [E]RROR: A pair that cannot be monitored is reported at once, the other pairs keep running
    [Fact]
    public async Task ExecuteAsync_ReportsInvalidPairImmediately_AndKeepsMonitoringOthers()
    {
        // Arrange
        var invalidPair = new MonitorPairConfig { Name = "InvalidPair", Main = new MonitorTargetConfig { Type = "Dokcer" } };
        _settings.MonitorPairs.Insert(0, invalidPair);
        _targetFactoryMock.Setup(f => f.Create(invalidPair.Main)).Throws(new NotSupportedException("Target type 'Dokcer' is not supported."));
        UseTargets(new NoOpMonitor(), new NoOpMonitor());

        // Act
        await _sut.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => _workerLogger.Entries.Any(e => e.Level == LogLevel.Critical));
        await Wait.UntilAsync(() => Snapshot?.MainHealth is not null);

        // Assert
        var entry = Assert.Single(_workerLogger.Entries, e => e.Level == LogLevel.Critical);
        Assert.Contains("InvalidPair", entry.Message);
        Assert.IsType<NotSupportedException>(entry.Exception);
        Assert.Null(_pairManager.Get("InvalidPair")); // The API must not show a pair that is not monitored
        Assert.False(_sut.ExecuteTask!.IsCompleted, "The valid pair must still be monitored.");

        await _sut.StopAsync(CancellationToken.None);
    }

    // [E]RROR: If no pair can be monitored, the worker fails, so the host stops instead of running without a purpose
    [Fact]
    public async Task ExecuteAsync_Fails_WhenNoPairCanBeMonitored()
    {
        // Arrange
        _targetFactoryMock.Setup(f => f.Create(It.IsAny<MonitorTargetConfig>())).Throws(new NotSupportedException("not supported"));

        // Act
        await _sut.StartAsync(CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<NotSupportedException>(() => _sut.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
