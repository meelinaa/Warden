using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Warden.Application.Configuration;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;
using Warden.Infrastructure.Monitoring.Targets;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Application.Monitoring;

public class PairRunnerTests : MonitoringTests
{
    private readonly FakeTimeProvider _time = new();

    /// <summary>
    /// Creates a runner that has not been started, and returns its state machine.
    /// </summary>
    private async Task<PairStateMachine> CreateHealthyPairAsync(IMonitorTarget main, IMonitorTarget fallback)
    {
        UseTargets(main, fallback);
        CreateFactory(_time).Create(_pair);
        var machine = _pairManager.Get("TestPair")!;
        await machine.FireAsync(PairTrigger.Initialized);
        return machine;
    }

    /// <summary>
    /// Lets the time pass, so the pair is checked again and again until the condition is met.
    /// </summary>
    private static Task CheckUntilAsync(FakeTimeProvider time, Func<bool> condition) => Wait.UntilAsync(() =>
    {
        time.Advance(TimeSpan.FromSeconds(1)); // Leads to the next check
        return condition();
    });

    // [R]IGHT: The admin is informed about a failover
    [Fact]
    public async Task Pair_SendsEmail_AfterFailover()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(Mock.Of<IMonitorTarget>(), Mock.Of<IMonitorTarget>());

        // Act: FireAsync is internal, but visible for the tests
        await machine.FireAsync(PairTrigger.HealthCheckFailed);
        await machine.FireAsync(PairTrigger.DegradedThresholdReached);

        // Assert
        await Wait.UntilAsync(() => !_subjects.IsEmpty);
        Assert.Equal(["MAIN SERVICE CRASHED"], _subjects);
    }

    // [R]IGHT: The admin also learns whether the return to the main service works
    [Theory]
    [InlineData(HealthStatus.Running, "SERVICE RECOVERED")]
    [InlineData(HealthStatus.Crashed, "RECOVERY FAILED")]
    public async Task Pair_SendsEmail_AfterRecovery(HealthStatus statusDuringRecovery, string expectedSubject)
    {
        // Arrange
        var mainMock = new Mock<IMonitorTarget>();
        mainMock.SetupSequence(m => m.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(HealthStatus.Crashed)
            .ReturnsAsync(HealthStatus.Running)
            .ReturnsAsync(statusDuringRecovery);
        (_pair.FailureThreshold, _pair.RecoveryThreshold) = (1, 1);
        var machine = await CreateHealthyPairAsync(mainMock.Object, new NoOpMonitor());

        // Act
        for (var i = 0; i < 3; i++)
            await machine.TickAsync(CancellationToken.None);

        // Assert
        await Wait.UntilAsync(() => _subjects.Count >= 2);
        Assert.Equal(["MAIN SERVICE CRASHED", expectedSubject], _subjects);
    }

    // [R]IGHT: The admin learns that the fallback failed and when it is running again
    [Fact]
    public async Task Pair_SendsEmails_WhenFallbackFailsAndRecovers()
    {
        // Arrange
        var fallback = new FakeMonitorTarget(HealthStatus.Stopped) { StartError = new Exception("port in use") };
        (_pair.FailureThreshold, _pair.RecoveryThreshold) = (1, 1);
        var machine = await CreateHealthyPairAsync(new FakeMonitorTarget(HealthStatus.Crashed), fallback);

        // Act
        await machine.TickAsync(CancellationToken.None); // Failover, the fallback cannot be started
        fallback.StartError = null;
        await machine.TickAsync(CancellationToken.None); // The fallback is started
        await machine.TickAsync(CancellationToken.None); // The fallback is running

        // Assert
        await Wait.UntilAsync(() => _subjects.Count >= 3);
        Assert.Equal(["MAIN SERVICE CRASHED", "FALLBACK FAILED", "FALLBACK RECOVERED"], _subjects);
    }

    // [R]IGHT: The admin learns that both services were running and if the fallback cannot be stopped
    [Fact]
    public async Task Pair_SendsEmails_WhenFallbackRunsNextToMainService()
    {
        // Arrange
        var fallback = new FakeMonitorTarget(HealthStatus.Running) { StopError = new Exception("access denied") };
        _pair.RecoveryThreshold = 1;
        var machine = await CreateHealthyPairAsync(new FakeMonitorTarget(HealthStatus.Running), fallback);

        // Act
        await machine.TickAsync(CancellationToken.None); // The fallback cannot be stopped
        fallback.StopError = null;
        await machine.TickAsync(CancellationToken.None); // The fallback is stopped

        // Assert
        await Wait.UntilAsync(() => _subjects.Count >= 2);
        Assert.Equal(["FALLBACK NOT STOPPED", "FALLBACK STOPPED"], _subjects);
    }

    // [R]IGHT: The log shows every change of the state, but this alone sends no email
    [Fact]
    public async Task Pair_LogsStateChanges()
    {
        // Arrange
        var machine = await CreateHealthyPairAsync(new FakeMonitorTarget(HealthStatus.Crashed), new NoOpMonitor());

        // Act
        await machine.TickAsync(CancellationToken.None);

        // Assert
        Assert.Contains(_logger.Entries, e => (e.Level, e.Message) == (LogLevel.Information, "Pair 'TestPair': The state has changed from Healthy to Degraded."));
        Assert.Empty(_emailNotifierMock.Invocations);
    }

    // [R]IGHT: A failed operation is only logged, because Warden deals with it itself
    [Fact]
    public async Task Pair_LogsFailedOperations()
    {
        // Arrange
        var main = new FakeMonitorTarget(HealthStatus.Running) { OnCheck = () => throw new Exception("daemon offline") };
        var machine = await CreateHealthyPairAsync(main, new NoOpMonitor());

        // Act
        await machine.TickAsync(CancellationToken.None);

        // Assert
        Assert.Contains(_logger.Entries, e => (e.Level, e.Message)
            == (LogLevel.Warning, "Operation failed in pair 'TestPair': Health check of the main target for 'TestPair' failed: daemon offline"));
        Assert.Empty(_emailNotifierMock.Invocations);
    }

    // [E]RROR: If an email cannot be sent, the log shows why, and the failover still works.
    // The clock does not move, so there is no second attempt.
    [Fact]
    public async Task Pair_LogsFailedEmail_AndCompletesFailover()
    {
        // Arrange
        var error = new Exception("SMTP down");
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ThrowsAsync(error);
        var fallback = new FakeMonitorTarget(HealthStatus.Stopped);
        var machine = await CreateHealthyPairAsync(new FakeMonitorTarget(HealthStatus.Crashed), fallback);

        // Act
        await machine.FireAsync(PairTrigger.HealthCheckFailed);
        await machine.FireAsync(PairTrigger.DegradedThresholdReached);
        await Wait.UntilAsync(() => _logger.Entries.Any(e => e.Exception == error));

        // Assert
        Assert.Equal((PairState.FallbackActive, HealthStatus.Running), (machine.CurrentState, fallback.Status));
        Assert.Contains(_logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("'TestPair' (MAIN SERVICE CRASHED): SMTP down"));
        _emailNotifierMock.Verify(e => e.SendAlertAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Once);
    }

    // [R]IGHT: The monitoring loop sends the collected alerts of an unstable service. The cooldown comes from the configuration.
    [Fact]
    public async Task RunAsync_SendsSummary_WhenAlertsAreRepeated()
    {
        // Arrange: The main service fails with every third check, so the pair switches all the time
        var checks = 0;
        var mainMock = new Mock<IMonitorTarget>();
        mainMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Interlocked.Increment(ref checks) % 3 == 1 ? HealthStatus.Crashed : HealthStatus.Running);
        UseTargets(mainMock.Object, new NoOpMonitor());
        (_pair.FailureThreshold, _pair.RecoveryThreshold) = (1, 1);
        _settings.AlertCooldownMinutes = 1; // The default would be 10

        // Act
        var run = CreateFactory(_time).Create(_pair).RunAsync(_stopping.Token);
        await CheckUntilAsync(_time, () => _subjects.Contains("REPEATED ALERTS"));
        _stopping.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(3, _subjects.Count(s => s == "MAIN SERVICE CRASHED"));
        Assert.Equal(3, _subjects.Count(s => s == "SERVICE RECOVERED"));
        Assert.Equal("REPEATED ALERTS", _subjects.ElementAt(6));
        Assert.InRange(_time.GetUtcNow() - _time.Start, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10));
    }

    // [R]IGHT: Warden asks before every check whether the pair is in maintenance, and the admin is informed at the beginning and at the end
    [Fact]
    public async Task RunAsync_LeavesServicesAlone_DuringMaintenance()
    {
        // Arrange: Without maintenance, the first check would lead to a failover
        var main = new FakeMonitorTarget(HealthStatus.Crashed);
        var fallback = new FakeMonitorTarget(HealthStatus.Stopped);
        UseTargets(main, fallback);
        (_pair.FailureThreshold, _pair.AutomaticRecovery) = (1, false);
        _maintenanceMode.IsActive = true;

        // Act
        var run = CreateFactory(_time).Create(_pair).RunAsync(_stopping.Token);
        for (var check = 0; check < 5; check++)
        {
            var lastCheck = Snapshot?.LastCheckedAt;
            await CheckUntilAsync(_time, () => Snapshot?.LastCheckedAt > (lastCheck ?? DateTimeOffset.MinValue));
        }

        var duringMaintenance = (Snapshot?.State, main.Stops, fallback.Starts);
        _maintenanceMode.IsActive = false;
        await CheckUntilAsync(_time, () => fallback.Starts > 0);
        _stopping.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal((PairState.Maintenance, 0, 0), duringMaintenance);
        Assert.Equal(PairState.FallbackActive, Snapshot?.State);
        Assert.Equal(["MAINTENANCE", "MAINTENANCE", "MAIN SERVICE CRASHED"], _subjects);
    }

    // [R]IGHT: During a recovery, both services are running. When Warden is stopped, only the fallback keeps running.
    [Fact]
    public async Task RunAsync_StopsMainService_WhenStoppedDuringRecovery()
    {
        // Arrange
        var main = new FakeMonitorTarget(HealthStatus.Crashed);
        var fallback = new FakeMonitorTarget(HealthStatus.Stopped);
        UseTargets(main, fallback);
        (_pair.FailureThreshold, _pair.RecoveryThreshold) = (1, 1000); // The recovery takes long enough
        var run = CreateFactory(_time).Create(_pair).RunAsync(_stopping.Token);
        await CheckUntilAsync(_time, () => Snapshot is { State: PairState.Recovering, FallbackHealth: HealthStatus.Running });

        // Act
        _stopping.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal((HealthStatus.Stopped, HealthStatus.Running), (main.Status, fallback.Status));
    }

    // [C]ROSS-CHECK: The services come first. A mail server that does not answer must not delay the stop of the main service.
    // After 30 seconds, Warden ends without waiting any longer for its emails.
    [Fact]
    public async Task RunAsync_StopsMainService_BeforeWaitingForEmails()
    {
        // Arrange: No email is ever sent
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("TestPair", It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new TaskCompletionSource().Task);
        var main = new FakeMonitorTarget(HealthStatus.Crashed);
        UseTargets(main, new FakeMonitorTarget(HealthStatus.Stopped));
        (_pair.FailureThreshold, _pair.RecoveryThreshold) = (1, 1000); // The recovery takes long enough
        var time = new ObservableTimeProvider(DateTimeOffset.UnixEpoch);
        var run = CreateFactory(time).Create(_pair).RunAsync(_stopping.Token);
        await CheckUntilAsync(time, () => Snapshot is { State: PairState.Recovering, FallbackHealth: HealthStatus.Running });
        await Wait.UntilAsync(() => time.Waits > 0);

        // Act
        var waitsBefore = time.Waits;
        _stopping.Cancel();
        await Wait.UntilAsync(() => time.Waits > waitsBefore); // Now, Warden waits for its emails
        var statusWhileWaiting = main.Status;

        time.Advance(TimeSpan.FromSeconds(30) - TimeSpan.FromTicks(1));
        await Task.Delay(50); // Enough time for an end that comes too early
        var endedTooEarly = run.IsCompleted;
        time.Advance(TimeSpan.FromTicks(1));
        await run.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal((HealthStatus.Stopped, false), (statusWhileWaiting, endedTooEarly));
    }

    // [R]IGHT: When Warden is stopped, it first sends all alerts, also those that are still being collected
    [Fact]
    public async Task RunAsync_SendsAllAlerts_WhenStopped()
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
        UseTargets(mainMock.Object, new NoOpMonitor());
        (_pair.FailureThreshold, _pair.RecoveryThreshold) = (1, 1);
        var run = CreateFactory(_time).Create(_pair).RunAsync(_stopping.Token);

        // Only three alerts of a kind are sent at once.
        await CheckUntilAsync(_time, () => _logger.Entries.Count(e => e.Message.Contains("MAIN SERVICE CRASHED")) >= 4);

        // Act
        _stopping.Cancel();
        await summaryRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var endedBeforeEmail = run.IsCompleted;
        summarySent.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.False(endedBeforeEmail);
        _emailNotifierMock.Verify(e => e.SendAlertAsync("TestPair", "REPEATED ALERTS", It.IsAny<string>()), Times.Once);
    }

    // [B]OUNDARY: The next check comes exactly after the configured interval
    [Fact]
    public async Task RunAsync_ChecksAgain_ExactlyAfterInterval()
    {
        // Arrange: Without the context of the test runner, the loop continues directly when the clock moves
        SynchronizationContext.SetSynchronizationContext(null);
        var checks = 0;
        UseTargets(new FakeMonitorTarget(HealthStatus.Running) { OnCheck = () => checks++ }, new NoOpMonitor());
        _pair.HealthCheckIntervalSeconds = 30;
        var run = CreateFactory(_time).Create(_pair).RunAsync(_stopping.Token);

        // Act
        _time.Advance(TimeSpan.FromSeconds(30) - TimeSpan.FromTicks(1));
        var checksBeforeInterval = Volatile.Read(ref checks);
        _time.Advance(TimeSpan.FromTicks(1));
        await Wait.UntilAsync(() => Volatile.Read(ref checks) > 1);
        _stopping.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal((1, 2), (checksBeforeInterval, checks));
    }

    // [R]IGHT: The checks begin at regular intervals, so a service that hangs does not delay the failover.
    // [B]OUNDARY: If a check takes longer than the interval, the next one follows at once.
    [Theory]
    [InlineData(10, new double[] { 0, 30, 60, 90 })]
    [InlineData(45, new double[] { 0, 45, 90, 135 })]
    public async Task RunAsync_ChecksRegularly_NoMatterHowLongACheckTakes(int checkSeconds, double[] expected)
    {
        // Arrange: Without the context of the test runner, the loop continues directly when the clock moves
        SynchronizationContext.SetSynchronizationContext(null);
        var checks = new List<double>();
        var mainMock = new Mock<IMonitorTarget>();
        mainMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).Returns(async () =>
        {
            checks.Add((_time.GetUtcNow() - _time.Start).TotalSeconds);
            await Task.Delay(TimeSpan.FromSeconds(checkSeconds), _time);
            return HealthStatus.Running;
        });
        UseTargets(mainMock.Object, new NoOpMonitor());
        _pair.HealthCheckIntervalSeconds = 30;

        // Act
        _ = CreateFactory(_time).Create(_pair).RunAsync(_stopping.Token);
        for (var second = 0; checks.Count < expected.Length && second < 200; second++)
            _time.Advance(TimeSpan.FromSeconds(1));

        // Assert
        Assert.Equal(expected, checks);
    }

    // [R]IGHT: If the main service hangs, every check takes 5 seconds. With the defaults, the fallback still takes over
    // after three checks, so after 15 seconds.
    [Fact]
    public async Task RunAsync_FailsOverAfter15Seconds_WhenMainServiceHangs()
    {
        // Arrange
        SynchronizationContext.SetSynchronizationContext(null);
        var mainMock = new Mock<IMonitorTarget>();
        mainMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).Returns(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), _time);
            return HealthStatus.Crashed;
        });
        var fallbackStartedAfter = -1.0;
        var fallback = new FakeMonitorTarget(HealthStatus.Stopped) { OnStart = () => fallbackStartedAfter = (_time.GetUtcNow() - _time.Start).TotalSeconds };
        UseTargets(mainMock.Object, fallback);
        _pair.HealthCheckIntervalSeconds = new MonitorPairConfig().HealthCheckIntervalSeconds;

        // Act
        _ = CreateFactory(_time).Create(_pair).RunAsync(_stopping.Token);
        for (var second = 0; fallback.Starts == 0 && second < 60; second++)
            _time.Advance(TimeSpan.FromSeconds(1));

        // Assert
        Assert.Equal(15, fallbackStartedAfter);
    }

    // [B]OUNDARY: After Warden has started or stopped a service, the next check only follows after the whole interval.
    // Otherwise, a fallback that has just been started would have less time to get ready. This also applies to a long failover.
    [Theory]
    [InlineData(20, new double[] { 0, 50, 80, 110 })]
    [InlineData(100, new double[] { 0, 130, 160, 190 })]
    public async Task RunAsync_WaitsForTheWholeInterval_AfterAFailover(int failoverSeconds, double[] expected)
    {
        // Arrange: Stopping the main service takes a while
        SynchronizationContext.SetSynchronizationContext(null);
        var checks = new List<double>();
        var mainMock = new Mock<IMonitorTarget>();
        mainMock.Setup(m => m.StopAsync(It.IsAny<CancellationToken>())).Returns(() => Task.Delay(TimeSpan.FromSeconds(failoverSeconds), _time));
        mainMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            checks.Add((_time.GetUtcNow() - _time.Start).TotalSeconds);
            return HealthStatus.Crashed;
        });
        UseTargets(mainMock.Object, new FakeMonitorTarget(HealthStatus.Stopped));
        (_pair.HealthCheckIntervalSeconds, _pair.FailureThreshold, _pair.AutomaticRecovery) = (30, 1, false);

        // Act
        _ = CreateFactory(_time).Create(_pair).RunAsync(_stopping.Token);
        for (var second = 0; checks.Count < expected.Length && second < 300; second++)
            _time.Advance(TimeSpan.FromSeconds(1));

        // Assert
        Assert.Equal(expected, checks);
        Assert.Equal(PairState.FallbackActive, Snapshot?.State);
    }

    // [E]RROR: An unexpected error in a tick is logged and does not end the monitoring
    [Fact]
    public async Task RunAsync_LogsErrorAndKeepsMonitoring_WhenTickFails()
    {
        // Arrange: The state machine handles all errors from checking, starting and stopping targets.
        // A bug elsewhere in a target is not handled, so it reaches the runner. It only occurs once.
        var requests = 0;
        var fallbackMock = new Mock<IMonitorTarget>();
        fallbackMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(HealthStatus.Running);
        fallbackMock.Setup(m => m.IsObserveOnly)
            .Returns(() => Interlocked.Increment(ref requests) == 1 ? throw new InvalidOperationException("bug in target") : true);
        UseTargets(new FakeMonitorTarget(HealthStatus.Running), fallbackMock.Object);
        _pair.RecoveryThreshold = 1;

        // Act
        var run = CreateFactory(_time).Create(_pair).RunAsync(_stopping.Token);
        await CheckUntilAsync(_time, () => Volatile.Read(ref requests) >= 2);

        // Assert
        var entry = Assert.Single(_logger.Entries, e => e.Level >= LogLevel.Error);
        Assert.Contains("TestPair", entry.Message);
        Assert.Equal("bug in target", entry.Exception?.Message);
        Assert.False(run.IsCompleted);
    }
}
