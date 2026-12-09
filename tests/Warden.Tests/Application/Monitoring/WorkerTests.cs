using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;
using Warden.Application.Notifications;
using Warden.Application.Storage;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;
using Warden.Infrastructure.Monitoring.Targets;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Application.Monitoring;

public class WorkerTests : MonitoringTests
{
    private readonly CapturingLogger<Worker> _workerLogger = new();
    private readonly CapturingLogger<PairSupervisor> _supervisorLogger = new();
    private readonly PairCatalog _catalog;
    private readonly Worker _sut;

    public WorkerTests()
    {
        // The pairs are checked when Warden starts, so the main service needs a valid type. Its target is not real.
        _pair.Main = new MonitorTargetConfig { Type = "Ping", HealthCheckUrl = "http://test.local/main" };
        var factory = CreateFactory();
        var supervisor = new PairSupervisor(factory, _pairManager, Checkpoints!, _feed, _supervisorLogger);
        _catalog = new PairCatalog(new FakePairStore(), supervisor, Options.Create(_settings), new MonitorSettingsValidator(isWindows: true), _feed,
            NullLogger<PairCatalog>.Instance);
        _sut = new Worker(_catalog, supervisor, factory, _workerLogger);
    }

    /// <summary>
    /// Starts the worker like the host: The pairs have been loaded before.
    /// </summary>
    private async Task StartWorkerAsync()
    {
        await _catalog.LoadAsync(CancellationToken.None);
        await _sut.StartAsync(CancellationToken.None);
    }

    /// <summary>
    /// Creates a second pair. Its targets have to be set up as well.
    /// </summary>
    private static MonitorPairConfig CreateOtherPair() => new()
    {
        Name = "OtherPair",
        Main = new MonitorTargetConfig { Type = "Ping", HealthCheckUrl = "http://test.local/other" },
        Fallback = new MonitorTargetConfig { Type = "none" }
    };

    // [R]IGHT: The worker monitors the pair until it is stopped
    [Fact]
    public async Task ExecuteAsync_StartsLoopsAndRegistersPairs()
    {
        // Arrange
        UseTargets(new FakeMonitorTarget(HealthStatus.Running), new FakeMonitorTarget(HealthStatus.Stopped));

        // Act
        await StartWorkerAsync();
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
        var slowPair = CreateOtherPair();
        _settings.MonitorPairs.Insert(0, slowPair);
        var slowMock = new Mock<IMonitorTarget>();
        slowMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken ct) => Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => HealthStatus.Running, ct));
        _targetFactoryMock.Setup(f => f.Create(slowPair.Main)).Returns(slowMock.Object);
        _targetFactoryMock.Setup(f => f.Create(slowPair.Fallback)).Returns(new NoOpMonitor());
        UseTargets(new FakeMonitorTarget(HealthStatus.Running), new NoOpMonitor());

        // Act
        await StartWorkerAsync();
        await Wait.UntilAsync(() => Snapshot?.LastCheckedAt is not null);
        await _sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(PairState.Healthy, Snapshot?.State);
        Assert.Null(_pairManager.Get("OtherPair")?.Snapshot.LastCheckedAt);
    }

    // [E]RROR: Some operations block their thread, for example starting a Windows service. This must not delay other pairs either.
    [Fact]
    public async Task ExecuteAsync_MonitorsOtherPairs_WhileOneBlocksItsThread()
    {
        // Arrange
        using var isBlocked = new ManualResetEventSlim();
        using var mayContinue = new ManualResetEventSlim();
        void Block()
        {
            isBlocked.Set();
            mayContinue.Wait(TimeSpan.FromSeconds(20));
        }

        var blockingPair = CreateOtherPair();
        _settings.MonitorPairs.Insert(0, blockingPair);
        _targetFactoryMock.Setup(f => f.Create(blockingPair.Main)).Returns(new FakeMonitorTarget(HealthStatus.Running) { OnCheck = Block });
        _targetFactoryMock.Setup(f => f.Create(blockingPair.Fallback)).Returns(new NoOpMonitor());
        UseTargets(new FakeMonitorTarget(HealthStatus.Running), new NoOpMonitor());

        // Act
        await StartWorkerAsync();
        await Wait.UntilAsync(() => isBlocked.IsSet && Snapshot?.LastCheckedAt is not null);
        var blockedSnapshot = _pairManager.Get("OtherPair")?.Snapshot;
        mayContinue.Set();
        await _sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.NotNull(blockedSnapshot);
        Assert.Null(blockedSnapshot.LastCheckedAt);
    }

    // [E]RROR: The last emails of a pair that was renamed are still sent
    [Fact]
    public async Task ExecuteAsync_SendsEmailsOfRemovedPairs()
    {
        // Arrange
        UseTargets(new FakeMonitorTarget(HealthStatus.Running), new NoOpMonitor());
        _checkpointStore.State = new SavedState(DateTimeOffset.UtcNow, new Dictionary<string, SavedPair>
        {
            ["Old name"] = new(null, [new UnsentEmail("SERVICE RECOVERED", "text", DateTimeOffset.UtcNow)])
        });
        await Checkpoints!.LoadAsync(CancellationToken.None);

        // Act
        await StartWorkerAsync();
        await Wait.UntilAsync(() => _emailNotifierMock.Invocations.Count > 0);
        await _sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        _emailNotifierMock.Verify(e => e.SendAlertAsync("Old name", "SERVICE RECOVERED", "text", It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()), Times.Once);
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
        await StartWorkerAsync();
        await handler.WaitForRequestAsync();
        await _sut.StopAsync(CancellationToken.None);

        // Assert
        containersMock.Verify(c => c.StopContainerAsync(It.IsAny<string>(), It.IsAny<ContainerStopParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(0, fallback.Starts);
        Assert.Equal(PairState.Startup, Snapshot?.State); // The first check has no result.
        Assert.DoesNotContain(_logger.Entries, e => e.Level >= LogLevel.Error);
        Assert.DoesNotContain(_workerLogger.Entries, e => e.Level >= LogLevel.Error);
        Assert.DoesNotContain(_supervisorLogger.Entries, e => e.Level >= LogLevel.Error);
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
        await StartWorkerAsync();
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

    // [B]OUNDARY: Without pairs, Warden is running but monitors nothing. This must not go unnoticed. It keeps running,
    // because pairs can be added in the dashboard.
    [Fact]
    public async Task ExecuteAsync_LogsWarning_WhenNoPairsAreConfigured()
    {
        // Arrange
        _settings.MonitorPairs.Clear();

        // Act
        await StartWorkerAsync();
        var isRunning = !_sut.ExecuteTask!.IsCompleted;
        await _sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Contains("No pairs are configured", Assert.Single(_workerLogger.Entries, e => e.Level == LogLevel.Warning).Message);
        Assert.True(isRunning);
        Assert.True(_sut.ExecuteTask.IsCompletedSuccessfully);
    }

    // [E]RROR: A pair that cannot be monitored is reported at once, the other pairs keep running
    [Fact]
    public async Task ExecuteAsync_ReportsPairThatCannotBeMonitoredImmediately_AndKeepsMonitoringOthers()
    {
        // Arrange
        var invalidPair = CreateOtherPair();
        invalidPair.Name = "InvalidPair";
        _settings.MonitorPairs.Insert(0, invalidPair);
        _targetFactoryMock.Setup(f => f.Create(invalidPair.Main)).Throws(new NotSupportedException("This target cannot be created."));
        UseTargets(new NoOpMonitor(), new NoOpMonitor());

        // Act
        await StartWorkerAsync();
        await Wait.UntilAsync(() => _supervisorLogger.Entries.Any(e => e.Level == LogLevel.Critical));
        await Wait.UntilAsync(() => Snapshot?.MainHealth is not null);

        // Assert
        var entry = Assert.Single(_supervisorLogger.Entries, e => e.Level == LogLevel.Critical);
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
        await StartWorkerAsync();

        // Assert
        await Assert.ThrowsAsync<NotSupportedException>(() => _sut.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
