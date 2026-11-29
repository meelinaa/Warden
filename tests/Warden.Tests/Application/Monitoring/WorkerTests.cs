using System.Collections.Concurrent;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;
using Warden.Application.Notifications;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;
using Warden.Infrastructure.Monitoring.Targets;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Application.Monitoring;

public class WorkerTests
{
    private readonly Mock<ILogger<Worker>> _loggerMock;
    private readonly Mock<IOptions<MonitorSettings>> _optionsMock;
    private readonly Mock<IMonitorTargetFactory> _targetFactoryMock;
    private readonly PairManager _pairManager;
    private readonly Mock<IEmailNotifier> _emailNotifierMock;
    private readonly FakeMaintenanceMode _maintenanceMode = new();
    private readonly Worker _sut;

    public WorkerTests()
    {
        _loggerMock = new Mock<ILogger<Worker>>();
        _optionsMock = new Mock<IOptions<MonitorSettings>>();
        _targetFactoryMock = new Mock<IMonitorTargetFactory>();
        _pairManager = new PairManager();
        _emailNotifierMock = new Mock<IEmailNotifier>();

        _optionsMock.Setup(o => o.Value).Returns(new MonitorSettings
        {
            MonitorPairs = new List<MonitorPairConfig>
            {
                new MonitorPairConfig
                {
                    Name = "TestPair",
                    HealthCheckIntervalSeconds = 1,
                    Main = new MonitorTargetConfig { Type = "none" },
                    Fallback = new MonitorTargetConfig { Type = "none" }
                }
            }
        });

        _sut = new Worker(_loggerMock.Object, _optionsMock.Object, _targetFactoryMock.Object, _pairManager, _emailNotifierMock.Object, _maintenanceMode);
    }

    private PairStateMachine CreatePair(MonitorPairConfig pair, IMonitorTarget main, IMonitorTarget fallback)
        => _sut.CreatePair(pair, main, fallback, _sut.CreateAlerts(pair.Name));

    // [R]IGHT: CreatePair constructs machine and wires up events correctly
    [Fact]
    public async Task CreatePair_WiresUpEvents_WhichCallEmailNotifier()
    {
        // Arrange
        var alerts = _sut.CreateAlerts("EventTestPair");
        var machine = _sut.CreatePair(new MonitorPairConfig { Name = "EventTestPair" }, Mock.Of<IMonitorTarget>(), Mock.Of<IMonitorTarget>(), alerts);

        // Act: FireAsync is internal, but visible for the tests
        await machine.FireAsync(PairTrigger.Initialized);
        await machine.FireAsync(PairTrigger.HealthCheckFailed);
        await machine.FireAsync(PairTrigger.DegradedThresholdReached);
        await alerts.PendingEmails.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        _emailNotifierMock.Verify(e => e.SendAlertAsync("EventTestPair", "MAIN SERVICE CRASHED", It.IsAny<string>()), Times.Once);
    }

    // [R]IGHT: Both thresholds are taken from the configuration
    [Fact]
    public async Task CreatePair_UsesThresholdsFromConfiguration()
    {
        // Arrange
        var mainMock = new Mock<IMonitorTarget>();
        var pair = new MonitorPairConfig { Name = "ThresholdPair", FailureThreshold = 2, RecoveryThreshold = 3 };
        var machine = CreatePair(pair, mainMock.Object, new NoOpMonitor());
        await machine.FireAsync(PairTrigger.Initialized);

        async Task<PairState> TickAsync(HealthStatus mainStatus)
        {
            mainMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(mainStatus);
            await machine.TickAsync(CancellationToken.None);
            return machine.CurrentState;
        }

        // Act & Assert
        Assert.Equal(PairState.Degraded, await TickAsync(HealthStatus.Crashed));
        Assert.Equal(PairState.MainDown, await TickAsync(HealthStatus.Crashed));
        Assert.Equal(PairState.Recovering, await TickAsync(HealthStatus.Running)); // Enters Recovering
        Assert.Equal(PairState.Recovering, await TickAsync(HealthStatus.Running)); // 1 of 3
        Assert.Equal(PairState.Recovering, await TickAsync(HealthStatus.Running)); // 2 of 3
        Assert.Equal(PairState.Healthy, await TickAsync(HealthStatus.Running)); // 3 of 3
    }

    // [R]IGHT: The admin is also informed about a recovery
    [Fact]
    public async Task CreatePair_SendsEmail_AfterRecovery()
    {
        // Arrange
        var mainMock = new Mock<IMonitorTarget>();
        mainMock.SetupSequence(m => m.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(HealthStatus.Crashed)
            .ReturnsAsync(HealthStatus.Running)
            .ReturnsAsync(HealthStatus.Running);
        var mailSent = new TaskCompletionSource();
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("RecoveryPair", "SERVICE RECOVERED", It.IsAny<string>()))
            .Returns(() => { mailSent.TrySetResult(); return Task.CompletedTask; });
        var pair = new MonitorPairConfig { Name = "RecoveryPair", FailureThreshold = 1, RecoveryThreshold = 1 };
        var machine = CreatePair(pair, mainMock.Object, new NoOpMonitor());
        await machine.FireAsync(PairTrigger.Initialized);

        // Act
        for (var i = 0; i < 3; i++)
            await machine.TickAsync(CancellationToken.None);

        // Assert
        await mailSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // [R]IGHT: The admin learns that the return to the main service failed
    [Fact]
    public async Task CreatePair_SendsEmail_WhenRecoveryFails()
    {
        // Arrange
        var mainMock = new Mock<IMonitorTarget>();
        mainMock.SetupSequence(m => m.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(HealthStatus.Crashed)
            .ReturnsAsync(HealthStatus.Running)
            .ReturnsAsync(HealthStatus.Crashed);
        var mailSent = new TaskCompletionSource();
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("RecoveryPair", "RECOVERY FAILED", It.IsAny<string>()))
            .Returns(() => { mailSent.TrySetResult(); return Task.CompletedTask; });
        var pair = new MonitorPairConfig { Name = "RecoveryPair", FailureThreshold = 1, RecoveryThreshold = 1 };
        var machine = CreatePair(pair, mainMock.Object, new NoOpMonitor());
        await machine.FireAsync(PairTrigger.Initialized);

        // Act
        for (var i = 0; i < 3; i++)
            await machine.TickAsync(CancellationToken.None);

        // Assert
        await mailSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // [R]IGHT: The admin learns that the fallback failed and when it is running again
    [Fact]
    public async Task CreatePair_SendsEmails_WhenFallbackFailsAndRecovers()
    {
        // Arrange
        var subjects = new ConcurrentQueue<string>();
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("FallbackPair", It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string _, string subject, string _) => { subjects.Enqueue(subject); return Task.CompletedTask; });
        var fallback = new FakeMonitorTarget(HealthStatus.Stopped) { StartError = new Exception("port in use") };
        var pair = new MonitorPairConfig { Name = "FallbackPair", FailureThreshold = 1, RecoveryThreshold = 1 };
        var machine = CreatePair(pair, new FakeMonitorTarget(HealthStatus.Crashed), fallback);
        await machine.FireAsync(PairTrigger.Initialized);

        // Act
        await machine.TickAsync(CancellationToken.None); // Failover, the fallback cannot be started
        fallback.StartError = null;
        await machine.TickAsync(CancellationToken.None); // The fallback is started
        await machine.TickAsync(CancellationToken.None); // The fallback is running

        // Assert
        await Wait.UntilAsync(() => subjects.Count >= 3);
        Assert.Equal(["FALLBACK FAILED", "FALLBACK RECOVERED", "MAIN SERVICE CRASHED"], subjects.Order());
    }

    // [R]IGHT: The admin learns that both services were running and if the fallback cannot be stopped
    [Fact]
    public async Task CreatePair_SendsEmails_WhenFallbackRunsNextToMainService()
    {
        // Arrange
        var subjects = new ConcurrentQueue<string>();
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("ParallelPair", It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string _, string subject, string _) => { subjects.Enqueue(subject); return Task.CompletedTask; });
        var fallback = new FakeMonitorTarget(HealthStatus.Running) { StopError = new Exception("access denied") };
        var pair = new MonitorPairConfig { Name = "ParallelPair", RecoveryThreshold = 1 };
        var machine = CreatePair(pair, new FakeMonitorTarget(HealthStatus.Running), fallback);
        await machine.FireAsync(PairTrigger.Initialized);

        // Act
        await machine.TickAsync(CancellationToken.None); // The fallback cannot be stopped
        fallback.StopError = null;
        await machine.TickAsync(CancellationToken.None); // The fallback is stopped

        // Assert
        await Wait.UntilAsync(() => subjects.Count >= 2);
        Assert.Equal(["FALLBACK NOT STOPPED", "FALLBACK STOPPED"], subjects.Order());
    }

    // [R]IGHT: The log shows every change of the state, but this alone sends no email
    [Fact]
    public async Task CreatePair_LogsStateChanges()
    {
        // Arrange
        var logger = new CapturingLogger<Worker>();
        var sut = new Worker(logger, _optionsMock.Object, _targetFactoryMock.Object, _pairManager, _emailNotifierMock.Object, _maintenanceMode);
        var pair = new MonitorPairConfig { Name = "LogPair" };
        var machine = sut.CreatePair(pair, new FakeMonitorTarget(HealthStatus.Crashed), new NoOpMonitor(), sut.CreateAlerts(pair.Name));
        await machine.FireAsync(PairTrigger.Initialized);

        // Act
        await machine.TickAsync(CancellationToken.None);

        // Assert
        Assert.Contains(logger.Entries, e => (e.Level, e.Message) == (LogLevel.Information, "Pair 'LogPair': The state has changed from Healthy to Degraded."));
        Assert.Empty(_emailNotifierMock.Invocations);
    }

    // [E]RROR: If an email cannot be sent, the log shows why, and the failover still works.
    // The clock does not move, so there is no second attempt.
    [Fact]
    public async Task CreatePair_LogsFailedEmail_AndCompletesFailover()
    {
        // Arrange
        var error = new Exception("SMTP down");
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ThrowsAsync(error);
        var logger = new CapturingLogger<Worker>();
        var sut = new Worker(logger, _optionsMock.Object, _targetFactoryMock.Object, _pairManager, _emailNotifierMock.Object, _maintenanceMode, new FakeTimeProvider());
        var fallback = new FakeMonitorTarget(HealthStatus.Stopped);
        var machine = sut.CreatePair(new MonitorPairConfig { Name = "ErrorPair" }, new FakeMonitorTarget(HealthStatus.Crashed), fallback, sut.CreateAlerts("ErrorPair"));

        // Act
        await machine.FireAsync(PairTrigger.Initialized);
        await machine.FireAsync(PairTrigger.HealthCheckFailed);
        await machine.FireAsync(PairTrigger.DegradedThresholdReached);
        await Wait.UntilAsync(() => logger.Entries.Any(e => e.Exception == error));

        // Assert
        Assert.Equal((PairState.FallbackActive, HealthStatus.Running), (machine.CurrentState, fallback.Status));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("'ErrorPair' (MAIN SERVICE CRASHED): SMTP down"));
        _emailNotifierMock.Verify(e => e.SendAlertAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Once);
    }

    // [R]IGHT: The monitoring loop sends the collected alerts of an unstable service. The cooldown comes from the configuration.
    [Fact]
    public async Task ExecuteAsync_SendsSummary_WhenAlertsAreRepeated()
    {
        // Arrange: The main service fails with every third check, so the pair switches all the time
        var checks = 0;
        var mainMock = new Mock<IMonitorTarget>();
        mainMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Interlocked.Increment(ref checks) % 3 == 1 ? HealthStatus.Crashed : HealthStatus.Running);
        var subjects = new ConcurrentQueue<string>();
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("TestPair", It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string _, string subject, string _) => { subjects.Enqueue(subject); return Task.CompletedTask; });

        _optionsMock.Object.Value.AlertCooldownMinutes = 1; // The default would be 10
        var pair = _optionsMock.Object.Value.MonitorPairs[0];
        pair.FailureThreshold = 1;
        pair.RecoveryThreshold = 1;
        _targetFactoryMock.Setup(f => f.Create(pair.Main)).Returns(mainMock.Object);
        _targetFactoryMock.Setup(f => f.Create(pair.Fallback)).Returns(new NoOpMonitor());
        var time = new FakeTimeProvider();
        var sut = new Worker(NullLogger<Worker>.Instance, _optionsMock.Object, _targetFactoryMock.Object, _pairManager, _emailNotifierMock.Object, _maintenanceMode, time);

        // Act
        await sut.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() =>
        {
            time.Advance(TimeSpan.FromSeconds(1)); // Leads to the next check
            return subjects.Contains("REPEATED ALERTS");
        });
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(3, subjects.Count(s => s == "MAIN SERVICE CRASHED"));
        Assert.Equal(3, subjects.Count(s => s == "SERVICE RECOVERED"));
        Assert.Equal("REPEATED ALERTS", subjects.ElementAt(6));
        Assert.InRange(time.GetUtcNow() - time.Start, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10));
    }

    // [R]IGHT: Warden asks before every check whether the pair is in maintenance, and the admin is informed at the beginning and at the end
    [Fact]
    public async Task ExecuteAsync_LeavesServicesAlone_DuringMaintenance()
    {
        // Arrange: Without maintenance, the first check would lead to a failover
        var subjects = new ConcurrentQueue<string>();
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("TestPair", It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string _, string subject, string _) => { subjects.Enqueue(subject); return Task.CompletedTask; });
        var main = new FakeMonitorTarget(HealthStatus.Crashed);
        var fallback = new FakeMonitorTarget(HealthStatus.Stopped);
        var pair = _optionsMock.Object.Value.MonitorPairs[0];
        pair.FailureThreshold = 1;
        pair.AutomaticRecovery = false;
        _targetFactoryMock.Setup(f => f.Create(pair.Main)).Returns(main);
        _targetFactoryMock.Setup(f => f.Create(pair.Fallback)).Returns(fallback);
        var time = new FakeTimeProvider();
        var sut = new Worker(NullLogger<Worker>.Instance, _optionsMock.Object, _targetFactoryMock.Object, _pairManager, _emailNotifierMock.Object, _maintenanceMode, time);
        _maintenanceMode.IsActive = true;

        // Act
        await sut.StartAsync(CancellationToken.None);
        for (var check = 0; check < 5; check++)
        {
            var lastCheck = _pairManager.Get("TestPair")?.Snapshot.LastCheckedAt;
            await Wait.UntilAsync(() =>
            {
                time.Advance(TimeSpan.FromSeconds(1)); // Leads to the next check
                return _pairManager.Get("TestPair")?.Snapshot.LastCheckedAt > (lastCheck ?? DateTimeOffset.MinValue);
            });
        }

        var duringMaintenance = (_pairManager.Get("TestPair")!.CurrentState, main.Stops, fallback.Starts);
        _maintenanceMode.IsActive = false;
        await Wait.UntilAsync(() =>
        {
            time.Advance(TimeSpan.FromSeconds(1));
            return fallback.Starts > 0;
        });
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal((PairState.Maintenance, 0, 0), duringMaintenance);
        Assert.Equal(PairState.FallbackActive, _pairManager.Get("TestPair")!.CurrentState);
        Assert.Equal(["MAINTENANCE", "MAINTENANCE", "MAIN SERVICE CRASHED"], subjects);
    }

    // [R]IGHT: During a recovery, both services are running. When Warden is stopped, only the fallback keeps running.
    [Fact]
    public async Task StopAsync_DuringRecovery_StopsMainService()
    {
        // Arrange
        var main = new FakeMonitorTarget(HealthStatus.Crashed);
        var fallback = new FakeMonitorTarget(HealthStatus.Stopped);
        var pair = _optionsMock.Object.Value.MonitorPairs[0];
        pair.FailureThreshold = 1;
        pair.RecoveryThreshold = 1000; // The recovery takes long enough
        _targetFactoryMock.Setup(f => f.Create(pair.Main)).Returns(main);
        _targetFactoryMock.Setup(f => f.Create(pair.Fallback)).Returns(fallback);
        var time = new FakeTimeProvider();
        var sut = new Worker(NullLogger<Worker>.Instance, _optionsMock.Object, _targetFactoryMock.Object, _pairManager, _emailNotifierMock.Object, _maintenanceMode, time);

        await sut.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() =>
        {
            time.Advance(TimeSpan.FromSeconds(1)); // Leads to the next check
            return _pairManager.Get("TestPair")?.Snapshot is { State: PairState.Recovering, FallbackHealth: HealthStatus.Running };
        });

        // Act
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal((HealthStatus.Stopped, HealthStatus.Running), (main.Status, fallback.Status));
    }

    // [C]ROSS-CHECK: The services come first. A mail server that does not answer must not delay the stop of the main service.
    // After 30 seconds, Warden ends without waiting any longer for its emails.
    [Fact]
    public async Task StopAsync_StopsMainService_BeforeWaitingForEmails()
    {
        // Arrange: No email is ever sent
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("TestPair", It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new TaskCompletionSource().Task);
        var main = new FakeMonitorTarget(HealthStatus.Crashed);
        var fallback = new FakeMonitorTarget(HealthStatus.Stopped);
        var pair = _optionsMock.Object.Value.MonitorPairs[0];
        pair.FailureThreshold = 1;
        pair.RecoveryThreshold = 1000; // The recovery takes long enough
        _targetFactoryMock.Setup(f => f.Create(pair.Main)).Returns(main);
        _targetFactoryMock.Setup(f => f.Create(pair.Fallback)).Returns(fallback);
        var time = new ObservableTimeProvider(DateTimeOffset.UnixEpoch);
        var sut = new Worker(NullLogger<Worker>.Instance, _optionsMock.Object, _targetFactoryMock.Object, _pairManager, _emailNotifierMock.Object, _maintenanceMode, time);

        await sut.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() =>
        {
            time.Advance(TimeSpan.FromSeconds(1)); // Leads to the next check
            return _pairManager.Get("TestPair")?.Snapshot is { State: PairState.Recovering, FallbackHealth: HealthStatus.Running };
        });
        await Wait.UntilAsync(() => time.Waits > 0);

        // Act
        var waitsBefore = time.Waits;
        var stopTask = sut.StopAsync(CancellationToken.None);
        await Wait.UntilAsync(() => time.Waits > waitsBefore); // Now, Warden waits for its emails
        var statusWhileWaiting = main.Status;

        time.Advance(TimeSpan.FromSeconds(30) - TimeSpan.FromTicks(1));
        await Task.Delay(50); // Enough time for an end that comes too early
        var stoppedTooEarly = stopTask.IsCompleted;
        time.Advance(TimeSpan.FromTicks(1));
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal((HealthStatus.Stopped, false), (statusWhileWaiting, stoppedTooEarly));
    }

    // [R]IGHT: When Warden is stopped, it first sends all alerts, also those that are still being collected
    [Fact]
    public async Task StopAsync_SendsAllAlerts()
    {
        // Arrange: The main service fails with every third check. The last email only arrives when the test allows it.
        var checks = 0;
        var mainMock = new Mock<IMonitorTarget>();
        mainMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Interlocked.Increment(ref checks) % 3 == 1 ? HealthStatus.Crashed : HealthStatus.Running);
        var summaryRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var summarySent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("TestPair", "REPEATED ALERTS", It.IsAny<string>()))
            .Returns(() => { summaryRequested.TrySetResult(); return summarySent.Task; });

        var pair = _optionsMock.Object.Value.MonitorPairs[0];
        pair.FailureThreshold = 1;
        pair.RecoveryThreshold = 1;
        _targetFactoryMock.Setup(f => f.Create(pair.Main)).Returns(mainMock.Object);
        _targetFactoryMock.Setup(f => f.Create(pair.Fallback)).Returns(new NoOpMonitor());
        var time = new FakeTimeProvider();
        var logger = new CapturingLogger<Worker>();
        var sut = new Worker(logger, _optionsMock.Object, _targetFactoryMock.Object, _pairManager, _emailNotifierMock.Object, _maintenanceMode, time);

        await sut.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() =>
        {
            time.Advance(TimeSpan.FromSeconds(1)); // Leads to the next check
            return logger.Entries.Count(e => e.Message.Contains("MAIN SERVICE CRASHED")) >= 4; // Only three are sent at once
        });

        // Act
        var stopTask = sut.StopAsync(CancellationToken.None);
        await summaryRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stoppedBeforeEmail = stopTask.IsCompleted;
        summarySent.SetResult();
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.False(stoppedBeforeEmail);
        _emailNotifierMock.Verify(e => e.SendAlertAsync("TestPair", "REPEATED ALERTS", It.IsAny<string>()), Times.Once);
    }

    // [R]IGHT: ExecuteAsync registers pairs and starts loop
    [Fact]
    public async Task ExecuteAsync_StartsLoopsAndRegistersPairs()
    {
        // Arrange
        var mainMock = new Mock<IMonitorTarget>();
        mainMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(HealthStatus.Running);

        var fallbackMock = new Mock<IMonitorTarget>();
        fallbackMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(HealthStatus.Stopped);

        _targetFactoryMock.Setup(f => f.Create(It.Is<MonitorTargetConfig>(c => c == _optionsMock.Object.Value.MonitorPairs[0].Main))).Returns(mainMock.Object);
        _targetFactoryMock.Setup(f => f.Create(It.Is<MonitorTargetConfig>(c => c == _optionsMock.Object.Value.MonitorPairs[0].Fallback))).Returns(fallbackMock.Object);

        // Act
        await _sut.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => _pairManager.Get("TestPair")?.Snapshot.LastCheckedAt is not null);
        await _sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        var machine = _pairManager.Get("TestPair");
        Assert.NotNull(machine);
        Assert.Equal(PairState.Healthy, machine.CurrentState); // Because main returns Running
    }

    // [B]OUNDARY: The next check comes exactly after the configured interval
    [Fact]
    public async Task ExecuteAsync_ChecksAgain_ExactlyAfterInterval()
    {
        // Arrange: Without the context of the test runner, the loop continues directly when the clock moves
        SynchronizationContext.SetSynchronizationContext(null);
        var checks = 0;
        var mainMock = new Mock<IMonitorTarget>();
        mainMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { Interlocked.Increment(ref checks); return HealthStatus.Running; });
        var pair = _optionsMock.Object.Value.MonitorPairs[0];
        pair.HealthCheckIntervalSeconds = 30;
        _targetFactoryMock.Setup(f => f.Create(pair.Main)).Returns(mainMock.Object);
        _targetFactoryMock.Setup(f => f.Create(pair.Fallback)).Returns(new NoOpMonitor());
        var time = new ObservableTimeProvider(DateTimeOffset.UnixEpoch);
        var sut = new Worker(NullLogger<Worker>.Instance, _optionsMock.Object, _targetFactoryMock.Object, _pairManager, _emailNotifierMock.Object, _maintenanceMode, time);
        await sut.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => time.Waits == 1); // The first check is done, and the pause has begun

        // Act
        time.Advance(TimeSpan.FromSeconds(30) - TimeSpan.FromTicks(1));
        var checksBeforeInterval = Volatile.Read(ref checks);
        time.Advance(TimeSpan.FromTicks(1));
        await Wait.UntilAsync(() => time.Waits == 2); // The next pause has begun
        var checksAfterInterval = Volatile.Read(ref checks);
        await sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal((1, 2), (checksBeforeInterval, checksAfterInterval));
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

        var fallbackMock = new Mock<IMonitorTarget>();
        fallbackMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(HealthStatus.Stopped);

        var pair = _optionsMock.Object.Value.MonitorPairs[0];
        _targetFactoryMock.Setup(f => f.Create(pair.Main)).Returns(main);
        _targetFactoryMock.Setup(f => f.Create(pair.Fallback)).Returns(fallbackMock.Object);

        var logger = new CapturingLogger<Worker>();
        var sut = new Worker(logger, _optionsMock.Object, _targetFactoryMock.Object, _pairManager, _emailNotifierMock.Object, _maintenanceMode);

        // Act
        await sut.StartAsync(CancellationToken.None);
        await handler.WaitForRequestAsync();
        await sut.StopAsync(CancellationToken.None);

        // Assert
        containersMock.Verify(c => c.StopContainerAsync(It.IsAny<string>(), It.IsAny<ContainerStopParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        fallbackMock.Verify(m => m.StartAsync(It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(PairState.Startup, _pairManager.Get("TestPair")!.CurrentState); // The first check has no result.
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Error);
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

        var pair = _optionsMock.Object.Value.MonitorPairs[0];
        pair.FailureThreshold = 1;
        _targetFactoryMock.Setup(f => f.Create(pair.Main)).Returns(mainMock.Object);
        _targetFactoryMock.Setup(f => f.Create(pair.Fallback)).Returns(fallback);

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
        _optionsMock.Object.Value.MonitorPairs.Clear();
        var logger = new CapturingLogger<Worker>();
        var sut = new Worker(logger, _optionsMock.Object, _targetFactoryMock.Object, _pairManager, _emailNotifierMock.Object, _maintenanceMode);

        // Act
        await sut.StartAsync(CancellationToken.None);
        await sut.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Contains("No pairs are configured", Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning).Message);
    }

    // [E]RROR: A pair that cannot be monitored is reported at once, the other pairs keep running
    [Fact]
    public async Task ExecuteAsync_ReportsInvalidPairImmediately_AndKeepsMonitoringOthers()
    {
        // Arrange
        var invalidPair = new MonitorPairConfig { Name = "InvalidPair", Main = new MonitorTargetConfig { Type = "Dokcer" } };
        _optionsMock.Object.Value.MonitorPairs.Insert(0, invalidPair);
        _targetFactoryMock.Setup(f => f.Create(It.IsAny<MonitorTargetConfig>())).Returns(new NoOpMonitor());
        _targetFactoryMock.Setup(f => f.Create(invalidPair.Main)).Throws(new NotSupportedException("Target type 'Dokcer' is not supported."));
        var logger = new CapturingLogger<Worker>();
        var sut = new Worker(logger, _optionsMock.Object, _targetFactoryMock.Object, _pairManager, _emailNotifierMock.Object, _maintenanceMode);

        // Act
        await sut.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => logger.Entries.Any(e => e.Level == LogLevel.Critical));
        await Wait.UntilAsync(() => _pairManager.Get("TestPair")?.LastMainHealth is not null);

        // Assert
        var entry = Assert.Single(logger.Entries, e => e.Level == LogLevel.Critical);
        Assert.Contains("InvalidPair", entry.Message);
        Assert.IsType<NotSupportedException>(entry.Exception);
        Assert.Null(_pairManager.Get("InvalidPair"));
        Assert.False(sut.ExecuteTask!.IsCompleted, "The valid pair must still be monitored.");

        await sut.StopAsync(CancellationToken.None);
    }

    // [B]OUNDARY: Without a positive interval a pair would be checked nonstop (0) or only once (negative)
    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task ExecuteAsync_ReportsPair_WhenIntervalIsNotPositive(int intervalSeconds)
    {
        // Arrange
        var invalidPair = new MonitorPairConfig { Name = "InvalidPair", HealthCheckIntervalSeconds = intervalSeconds };
        _optionsMock.Object.Value.MonitorPairs.Add(invalidPair);
        _targetFactoryMock.Setup(f => f.Create(It.IsAny<MonitorTargetConfig>())).Returns(new NoOpMonitor());
        var logger = new CapturingLogger<Worker>();
        var sut = new Worker(logger, _optionsMock.Object, _targetFactoryMock.Object, _pairManager, _emailNotifierMock.Object, _maintenanceMode);

        // Act
        await sut.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => logger.Entries.Any(e => e.Level == LogLevel.Critical));

        // Assert
        var entry = Assert.Single(logger.Entries, e => e.Level == LogLevel.Critical);
        Assert.Contains("InvalidPair", entry.Message);
        Assert.Null(_pairManager.Get("InvalidPair")); // The API must not show a pair that is not monitored

        await sut.StopAsync(CancellationToken.None);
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

    // [E]RROR: An unexpected error in a tick is logged and does not end the monitoring
    [Fact]
    public async Task ExecuteAsync_LogsErrorAndKeepsMonitoring_WhenTickFails()
    {
        // Arrange: The state machine handles all errors from checking, starting and stopping targets.
        // A bug elsewhere in a target is not handled, so it reaches the worker. It only occurs once.
        var requests = 0;
        var fallbackMock = new Mock<IMonitorTarget>();
        fallbackMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(HealthStatus.Running);
        fallbackMock.Setup(m => m.IsObserveOnly)
            .Returns(() => Interlocked.Increment(ref requests) == 1 ? throw new InvalidOperationException("bug in target") : true);

        var pair = _optionsMock.Object.Value.MonitorPairs[0];
        pair.RecoveryThreshold = 1;
        _targetFactoryMock.Setup(f => f.Create(pair.Main)).Returns(new FakeMonitorTarget(HealthStatus.Running));
        _targetFactoryMock.Setup(f => f.Create(pair.Fallback)).Returns(fallbackMock.Object);
        var logger = new CapturingLogger<Worker>();
        var time = new FakeTimeProvider();
        var sut = new Worker(logger, _optionsMock.Object, _targetFactoryMock.Object, _pairManager, _emailNotifierMock.Object, _maintenanceMode, time);

        // Act
        await sut.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => logger.Entries.Any(e => e.Level == LogLevel.Error));
        await Wait.UntilAsync(() =>
        {
            time.Advance(TimeSpan.FromSeconds(1)); // Leads to the next tick
            return Volatile.Read(ref requests) >= 2;
        });

        // Assert
        var entry = Assert.Single(logger.Entries, e => e.Level >= LogLevel.Error);
        Assert.Contains("TestPair", entry.Message);
        Assert.Equal("bug in target", entry.Exception?.Message);
        Assert.False(sut.ExecuteTask!.IsCompleted);

        await sut.StopAsync(CancellationToken.None);
    }
}
