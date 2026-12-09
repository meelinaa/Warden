using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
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
        Assert.Contains(_logger.Entries, e => e.Level == LogLevel.Information
            && e.Message == "Pair 'TestPair': The state has changed from Healthy to Degraded. The main service failed 1 check (status: Crashed).");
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
            .Setup(e => e.SendAlertAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()))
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
        _emailNotifierMock.Verify(e => e.SendAlertAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()), Times.Once);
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
            .Setup(e => e.SendAlertAsync("TestPair", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()))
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
            .Setup(e => e.SendAlertAsync("TestPair", "REPEATED ALERTS", It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()))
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
        _emailNotifierMock.Verify(e => e.SendAlertAsync("TestPair", "REPEATED ALERTS", It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()), Times.Once);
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
        // Arrange: Stopping the main service takes a while. The email is sent by another thread that also uses the clock. If the clock
        // moved in the meantime, the loop could continue in that thread. The handler therefore waits until the email has been sent.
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
        var runner = CreateFactory(_time).Create(_pair);
        _pairManager.Get("TestPair")!.On<PairAlert>(_ => SpinWait.SpinUntil(() => !_subjects.IsEmpty, TimeSpan.FromSeconds(5)));

        // Act
        _ = runner.RunAsync(_stopping.Token);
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

    /// <summary>
    /// Monitors the pair until the condition is met, and then ends Warden as usual.
    /// </summary>
    private async Task RunUntilAsync(PairRunnerFactory factory, Func<bool> condition)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        var run = factory.Create(_pair).RunAsync(stopping.Token);
        await CheckUntilAsync(_time, condition);
        stopping.Cancel();
        await CheckUntilAsync(_time, () => run.IsCompleted); // Warden may have to wait for its emails.
        await run;
    }

    private bool IsIn(PairState state) => Snapshot?.State == state;

    // [R]IGHT: The history contains every change of the state with its time and reason. When Warden is stopped, nobody checks the pair
    // any more. Like before the first check, the history shows this as Startup.
    [Fact]
    public async Task RunAsync_AddsChangesToHistory()
    {
        // Arrange
        UseTargets(new FakeMonitorTarget(HealthStatus.Crashed), new FakeMonitorTarget(HealthStatus.Stopped));
        (_pair.FailureThreshold, _pair.AutomaticRecovery) = (2, false);

        // Act
        await RunUntilAsync(CreateFactory(_time), () => IsIn(PairState.FallbackActive));

        // Assert
        var changes = History!.GetNewest("TestPair");
        Assert.Equal(
            [
                new HistoryEntry("TestPair", Snapshot!.StateChangedAt, PairState.Degraded, PairState.FallbackActive, "The main service failed 2 checks in a row (status: Crashed)."),
                new HistoryEntry("TestPair", _time.Start, PairState.Startup, PairState.Degraded, "The main service failed 1 check (status: Crashed).")
            ],
            changes.Skip(1));
        Assert.Equal((PairState.FallbackActive, PairState.Startup, "Warden has been stopped."), (changes[0].From, changes[0].To, changes[0].Reason));
        Assert.InRange(changes[0].Time, Snapshot.StateChangedAt, _time.GetUtcNow());
        Assert.DoesNotContain(_logger.Entries, e => e.Message.Contains("after the restart")); // It is a new pair.
    }

    // [E]RROR: Warden can crash at any time, so the state is saved after each check, and not only when Warden is stopped
    // or when there is a new email. For example, there is no email when Warden starts the main service again.
    [Fact]
    public async Task RunAsync_SavesStateAfterEachCheck()
    {
        // Arrange
        var main = new FakeMonitorTarget(HealthStatus.Crashed);
        UseTargets(main, new FakeMonitorTarget(HealthStatus.Stopped));
        _pair.RecoveryThreshold = 1000; // The recovery takes long enough
        var checksDuringRecovery = 0;
        main.OnCheck = () => checksDuringRecovery += IsIn(PairState.Recovering) ? 1 : 0;

        // Act: When the next check begins, the one that has started the recovery has ended. Warden is still running.
        _ = CreateFactory(_time).Create(_pair).RunAsync(_stopping.Token);
        await CheckUntilAsync(_time, () => checksDuringRecovery > 0);
        await SaveAsync();

        // Assert
        Assert.Equal(new PairCheckpoint(PairState.Recovering, Snapshot!.StateChangedAt) { Targets = "None, None", IsMainStartedByWarden = true },
            _checkpointStore.State?.Pairs["TestPair"].Checkpoint);
    }

    // [R]IGHT: An outage goes on after a restart. The admin is only informed at its beginning and its end.
    [Fact]
    public async Task RunAsync_ContinuesOutage_AfterRestart()
    {
        // Arrange
        var main = new FakeMonitorTarget(HealthStatus.Crashed);
        var fallback = new FakeMonitorTarget(HealthStatus.Stopped);
        UseTargets(main, fallback);
        _pair.AutomaticRecovery = false;
        await RunUntilAsync(CreateFactory(_time), () => IsIn(PairState.FallbackActive) && !_subjects.IsEmpty);
        var outageBeganAt = Snapshot!.StateChangedAt;

        // Act
        _time.Advance(TimeSpan.FromMinutes(10));
        var factory = await CreateFactoryAfterRestartAsync(_time);
        var checks = 0;
        main.OnCheck = () => checks++;
        await RunUntilAsync(factory, () => checks >= 10);
        var afterRestart = (Snapshot!.State, Snapshot.StateChangedAt);

        factory = await CreateFactoryAfterRestartAsync(_time);
        main.Status = HealthStatus.Running;
        await RunUntilAsync(factory, () => IsIn(PairState.Healthy));

        // Assert
        Assert.Equal((PairState.FallbackActive, outageBeganAt), afterRestart);
        Assert.Equal(["MAIN SERVICE CRASHED", "SERVICE RECOVERED"], _subjects);
        Assert.Equal((HealthStatus.Running, HealthStatus.Stopped), (main.Status, fallback.Status));
        Assert.Equal(2, _logger.Entries.Count(e => (e.Level, e.Message)
            == (LogLevel.Information, $"Pair 'TestPair' is still in the state FallbackActive after the restart (since {outageBeganAt:u}).")));
        Assert.Single(_logger.Entries, e => (e.Level, e.Message)
            == (LogLevel.Information, "Pair 'TestPair': After the restart, the main service failed 3 checks in a row (status: Stopped). Warden has repeated the failover."));
    }

    // [B]OUNDARY: After more than an hour, Warden does not know what has happened. It begins from the start and reports the outage again.
    [Fact]
    public async Task RunAsync_BeginsFromTheStart_AfterALongBreak()
    {
        // Arrange
        UseTargets(new FakeMonitorTarget(HealthStatus.Crashed), new FakeMonitorTarget(HealthStatus.Stopped));
        _pair.AutomaticRecovery = false;
        await RunUntilAsync(CreateFactory(_time), () => IsIn(PairState.FallbackActive) && !_subjects.IsEmpty);
        var factory = await CreateFactoryAfterRestartAsync(_time); // Saves the state
        var countBefore = History!.GetNewest("TestPair").Count;

        // Act
        _time.Advance(TimeSpan.FromMinutes(61));
        await RunUntilAsync(factory, () => IsIn(PairState.FallbackActive) && _subjects.Count >= 2);

        // Assert
        Assert.Equal(["MAIN SERVICE CRASHED", "MAIN SERVICE CRASHED"], _subjects);
        Assert.Equal(
            ["FallbackActive -> Startup: Warden has been stopped.", "Startup -> Degraded: The main service failed 1 check (status: Stopped)."],
            History.GetNewest("TestPair").Reverse().Skip(countBefore - 1).Take(2).Select(entry => $"{entry.From} -> {entry.To}: {entry.Reason}"));
    }

    // [C]ROSS-CHECK: There is no gap in the history. Every change begins with the state at the end of the one before. If Warden was not
    // stopped properly, nobody checked the pair from the last save on, so the history shows Startup from then on.
    [Theory]
    [InlineData(PairState.Healthy, "Healthy -> Startup at the last save")]
    [InlineData(PairState.Recovering, "Recovering -> Startup at the last save, Startup -> FallbackActive at the restart")]
    [InlineData(PairState.FallbackActive, "FallbackActive -> Startup at the last save, Startup -> FallbackActive at the restart")]
    [InlineData(PairState.Startup, "")]
    public async Task RunAsync_ClosesGapInHistory_AfterCrash(PairState lastState, string expected)
    {
        // Arrange
        UseTargets(new FakeMonitorTarget(HealthStatus.StartPending), new FakeMonitorTarget(HealthStatus.Running));
        _historyStore.Entries.Add(new HistoryEntry("TestPair", _time.Start - TimeSpan.FromMinutes(9), PairState.Maintenance, lastState, "Before the restart"));
        _checkpointStore.State = new SavedState(_time.Start, new Dictionary<string, SavedPair>
        {
            ["TestPair"] = new(new PairCheckpoint(lastState, _time.Start - TimeSpan.FromMinutes(9)), [])
        });
        var factory = await CreateFactoryAfterRestartAsync(_time);
        _time.Advance(TimeSpan.FromMinutes(5));
        var restartedAt = _time.GetUtcNow();

        // Act
        await RunUntilAsync(factory, () => Snapshot?.LastCheckedAt is not null);

        // Assert
        Assert.Equal(expected, DescribeGap(restartedAt));
    }

    // [B]OUNDARY: The gap never begins before the last change, because Warden was certainly running then. Without a saved state of the pair,
    // nobody knows when it was last checked, so the gap begins with its last change as well.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RunAsync_BeginsGapAfterCrash_NotBeforeTheLastChange(bool hasSavedState, bool containsPair)
    {
        // Arrange
        UseTargets(new FakeMonitorTarget(HealthStatus.StartPending), new FakeMonitorTarget(HealthStatus.Running));
        _historyStore.Entries.Add(new HistoryEntry("TestPair", _time.Start, PairState.Startup, PairState.Healthy, "Before the restart"));
        if (hasSavedState)
        {
            _checkpointStore.State = new SavedState(_time.Start - TimeSpan.FromMinutes(1), containsPair
                ? new Dictionary<string, SavedPair> { ["TestPair"] = new(new PairCheckpoint(PairState.Healthy, _time.Start), []) }
                : new Dictionary<string, SavedPair>());
        }
        var factory = await CreateFactoryAfterRestartAsync(_time);
        _time.Advance(TimeSpan.FromMinutes(5));

        // Act
        await RunUntilAsync(factory, () => Snapshot?.LastCheckedAt is not null);

        // Assert
        var gap = History!.GetNewest("TestPair").Reverse().Skip(1).First();
        Assert.Equal(("Healthy -> Startup", _time.Start), ($"{gap.From} -> {gap.To}", gap.Time));
    }

    // [E]RROR: The time of the last save only counts for a pair that Warden monitored before the restart. Otherwise, for example
    // after an update from a version without this entry, nobody knows when the pair was last checked, so the gap begins with its last change.
    [Fact]
    public async Task RunAsync_BeginsGapWithLastChange_WhenPairWasNotMonitoredBeforeRestart()
    {
        // Arrange: The history ends half a year ago. Warden ran until a minute ago, but with another pair.
        UseTargets(new FakeMonitorTarget(HealthStatus.StartPending), new FakeMonitorTarget(HealthStatus.Running));
        var lastChange = _time.Start - TimeSpan.FromDays(180);
        _historyStore.Entries.Add(new HistoryEntry("TestPair", lastChange, PairState.Startup, PairState.Healthy, "Before the restart"));
        _checkpointStore.State = new SavedState(_time.Start - TimeSpan.FromMinutes(1), new Dictionary<string, SavedPair>
        {
            ["OtherPair"] = new(new PairCheckpoint(PairState.Healthy, lastChange), [])
        });
        var factory = await CreateFactoryAfterRestartAsync(_time);

        // Act
        await RunUntilAsync(factory, () => Snapshot?.LastCheckedAt is not null);

        // Assert
        var gap = History!.GetNewest("TestPair").Reverse().Skip(1).First();
        Assert.Equal(("Healthy -> Startup", lastChange), ($"{gap.From} -> {gap.To}", gap.Time));
    }

    // [R]IGHT: After a proper stop, the gap begins with the stop. An outage goes on after the restart, and its new beginning says why.
    [Fact]
    public async Task RunAsync_ClosesGapInHistory_AfterProperStop()
    {
        // Arrange
        UseTargets(new FakeMonitorTarget(HealthStatus.Crashed), new FakeMonitorTarget(HealthStatus.Stopped));
        _pair.AutomaticRecovery = false;
        await RunUntilAsync(CreateFactory(_time), () => IsIn(PairState.FallbackActive) && !_subjects.IsEmpty);
        var outageBeganAt = Snapshot!.StateChangedAt;
        var stoppedAt = _time.GetUtcNow();
        var factory = await CreateFactoryAfterRestartAsync(_time);
        _time.Advance(TimeSpan.FromMinutes(10));

        // Act
        await RunUntilAsync(factory, () => Snapshot?.LastCheckedAt > stoppedAt);

        // Assert
        var gap = History!.GetNewest("TestPair").Reverse().Where(entry => entry.Reason.StartsWith("Warden has been", StringComparison.Ordinal)).Take(2).ToList();
        Assert.Equal(
            [("FallbackActive -> Startup", "Warden has been stopped."), ("Startup -> FallbackActive", "Warden has been restarted.")],
            gap.Select(entry => ($"{entry.From} -> {entry.To}", entry.Reason)));
        Assert.InRange(gap[0].Time, outageBeganAt, stoppedAt);
        Assert.Equal(stoppedAt + TimeSpan.FromMinutes(10), gap[1].Time);
        Assert.DoesNotContain(History.GetNewest("TestPair"), entry => entry.Reason.StartsWith("Warden did not record its stop", StringComparison.Ordinal));
    }

    /// <summary>
    /// Describes the entries that close the gap of the restart, in their order. The times are named, so a mistake is easy to read.
    /// </summary>
    private string DescribeGap(DateTimeOffset restartedAt) => string.Join(", ", History!.GetNewest("TestPair").Reverse()
        .Where(entry => entry.Reason is "Warden has been restarted."
            or "Warden did not record its stop, for example because of a crash. Until this time, it was certainly running.")
        .Select(entry => $"{entry.From} -> {entry.To} at " + (entry.Time == _time.Start ? "the last save" : entry.Time == restartedAt ? "the restart" : entry.Time.ToString("u"))));

    // [E]RROR: If Warden crashes during a failover, the alert has not been created yet. The saved state must not hide this outage.
    [Fact]
    public async Task RunAsync_ReportsOutage_AfterACrashDuringTheFailover()
    {
        // Arrange: Everything is saved while the fallback is being started. Then, Warden crashes.
        var main = new FakeMonitorTarget(HealthStatus.Crashed);
        var failover = new TaskCompletionSource();
        var fallbackMock = new Mock<IMonitorTarget>();
        fallbackMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(HealthStatus.Stopped);
        fallbackMock.Setup(m => m.StartAsync(It.IsAny<CancellationToken>())).Returns(failover.Task);
        UseTargets(main, fallbackMock.Object);
        _pair.AutomaticRecovery = false;
        _ = CreateFactory(_time).Create(_pair).RunAsync(_stopping.Token);
        await CheckUntilAsync(_time, () => IsIn(PairState.FallbackActive));
        var subjectsBefore = _subjects.Count;

        // Act
        var factory = await CreateFactoryAfterRestartAsync(_time);
        UseTargets(main, new FakeMonitorTarget(HealthStatus.Stopped));
        _ = factory.Create(_pair).RunAsync(_stopping.Token);
        await CheckUntilAsync(_time, () => !_subjects.IsEmpty);

        // Assert
        Assert.Equal(0, subjectsBefore);
        Assert.Equal(["MAIN SERVICE CRASHED"], _subjects);
    }

    // [C]ROSS-CHECK: Warden can crash right after it has sent an email. At this moment, the saved state must already match
    // what the admin knows now. If the email has not been saved as sent yet, it is only sent again.
    [Fact]
    public async Task RunAsync_SavesStateAndEmail_BeforeSending()
    {
        // Arrange: Remember what is saved whenever an email is sent
        var main = new FakeMonitorTarget(HealthStatus.Crashed);
        var fallback = new FakeMonitorTarget(HealthStatus.Stopped) { StartError = new Exception("port in use") };
        UseTargets(main, fallback);
        (_pair.FailureThreshold, _pair.RecoveryThreshold, _pair.AutomaticRecovery) = (1, 1, false);
        var saved = new List<(string Email, PairState? State, bool IsFallbackFailureReported, bool IsEmailSaved)>();
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("TestPair", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()))
            .Returns((string _, string subject, string text, IReadOnlyList<string> _, EmailRecipientField _) =>
            {
                var pair = _checkpointStore.State?.Pairs["TestPair"];
                lock (saved)
                {
                    saved.Add((subject, pair?.Checkpoint?.State, pair?.Checkpoint?.IsFallbackFailureReported == true,
                        pair?.UnsentEmails.Any(email => (email.Subject, email.Text) == (subject, text)) == true));
                    return Task.CompletedTask;
                }
            });

        int GetSentEmails()
        {
            lock (saved)
                return saved.Count;
        }

        // Act: There is no StorageWriter, so only the emails cause a save. After every alert, the check has to wait until its email
        // has been sent. Otherwise, the state could also have been updated after the check.
        var runner = CreateFactory(_time).Create(_pair);
        var alerts = 0;
        _pairManager.Get("TestPair")!.On<PairAlert>(async _ =>
        {
            alerts++;
            await Wait.UntilAsync(() => GetSentEmails() == alerts);
        });
        _ = runner.RunAsync(_stopping.Token);
        await CheckUntilAsync(_time, () =>
        {
            var emails = GetSentEmails();
            if (emails == 2)
                fallback.StartError = null;
            else if (emails == 3)
                main.Status = HealthStatus.Running;
            return emails == 4;
        });

        // Assert
        Assert.Equal(
            [
                ("MAIN SERVICE CRASHED", PairState.FallbackActive, false, true),
                ("FALLBACK FAILED", PairState.FallbackActive, true, true),
                ("FALLBACK RECOVERED", PairState.FallbackActive, false, true),
                ("SERVICE RECOVERED", PairState.Healthy, false, true)
            ],
            saved);
    }

    // [E]RROR: A program blocks the file with the old outage. The admin learns that this outage is over, and Warden is stopped.
    // If the service has failed again in the meantime, the old state must not hide this.
    [Fact]
    public async Task RunAsync_ReportsNewOutage_WhenOldStateCouldNotBeReplaced()
    {
        // Arrange: An outage has been saved
        var main = new FakeMonitorTarget(HealthStatus.Crashed);
        UseTargets(main, new FakeMonitorTarget(HealthStatus.Stopped));
        (_pair.FailureThreshold, _pair.RecoveryThreshold, _pair.AutomaticRecovery) = (1, 1, false);
        await RunUntilAsync(CreateFactory(_time), () => IsIn(PairState.FallbackActive) && !_subjects.IsEmpty);
        var factory = await CreateFactoryAfterRestartAsync(_time);
        Assert.Equal(PairState.FallbackActive, _checkpointStore.State?.Pairs["TestPair"].Checkpoint?.State);

        // Act
        _checkpointStore.Error = new IOException("file in use");
        main.Status = HealthStatus.Running;
        await RunUntilAsync(factory, () => _subjects.Count >= 2);
        await Assert.ThrowsAsync<IOException>(SaveAsync); // The last attempt
        _checkpointStore.Error = null;
        main.Status = HealthStatus.Crashed;

        factory = CreateFactory(_time);
        await Checkpoints!.LoadAsync(CancellationToken.None);
        await RunUntilAsync(factory, () => _subjects.Count >= 3);

        // Assert
        Assert.Equal(["MAIN SERVICE CRASHED", "SERVICE RECOVERED", "MAIN SERVICE CRASHED"], _subjects);
    }

    // [E]RROR: Warden can crash again right after its restart, before the first check has ended. Nothing must be lost then.
    // Without an email, nothing else would save the state.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_KeepsStateAndEmails_AfterASecondCrash(bool hasEmail)
    {
        // Arrange: The first check never ends, and the mail server does not answer
        var checkpoint = new PairCheckpoint(PairState.FallbackActive, _time.Start - TimeSpan.FromHours(3)) { Targets = "None, None", IsRecoveryFailureReported = true };
        UnsentEmail[] emails = hasEmail ? [new("RECOVERY FAILED", "text", _time.Start - TimeSpan.FromMinutes(9))] : [];
        _checkpointStore.State = new SavedState(_time.Start, new Dictionary<string, SavedPair> { ["TestPair"] = new(checkpoint, emails) });
        _emailNotifierMock.Setup(e => e.SendAlertAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>())).Returns(new TaskCompletionSource().Task);
        var mainMock = new Mock<IMonitorTarget>();
        mainMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).Returns(new TaskCompletionSource<HealthStatus>().Task);
        UseTargets(mainMock.Object, new FakeMonitorTarget(HealthStatus.Running));
        var factory = await CreateFactoryAfterRestartAsync(_time);

        // Act
        _time.Advance(TimeSpan.FromSeconds(1));
        _ = factory.Create(_pair).RunAsync(_stopping.Token);
        await SaveAsync();

        // Assert
        Assert.Equal((_time.GetUtcNow(), checkpoint), (_checkpointStore.State.SavedAt, _checkpointStore.State.Pairs["TestPair"].Checkpoint));
        Assert.Equal(emails, _checkpointStore.State.Pairs["TestPair"].UnsentEmails);
    }

    // [R]IGHT: When Warden is stopped, the recovery is cancelled. The saved state shows this as well.
    [Fact]
    public async Task RunAsync_SavesStateAfterTheRecoveryWasCancelled()
    {
        // Arrange
        UseTargets(new FakeMonitorTarget(HealthStatus.Crashed), new FakeMonitorTarget(HealthStatus.Stopped));
        (_pair.FailureThreshold, _pair.RecoveryThreshold) = (1, 1000); // The recovery takes long enough

        // Act
        await RunUntilAsync(CreateFactory(_time), () => Snapshot is { State: PairState.Recovering, FallbackHealth: HealthStatus.Running });
        await SaveAsync();

        // Assert: Afterwards, nobody checks the pair, so the history shows Startup.
        Assert.Equal(new PairCheckpoint(PairState.FallbackActive, Snapshot!.StateChangedAt) { Targets = "None, None" },
            _checkpointStore.State?.Pairs["TestPair"].Checkpoint);
        Assert.Equal(
            ["Recovering -> FallbackActive: Warden is being stopped, so it ends the recovery.", "FallbackActive -> Startup: Warden has been stopped."],
            _historyStore.Entries.TakeLast(2).Select(entry => $"{entry.From} -> {entry.To}: {entry.Reason}"));
    }

    // [E]RROR: If the mail server is down when Warden is stopped, the alert is sent after the restart, even after a long break.
    // Once it has been sent, another restart does not repeat it.
    [Theory]
    [InlineData(5)]
    [InlineData(5 * 60)]
    public async Task RunAsync_SendsUnsentEmails_AfterRestart(int breakMinutes)
    {
        // Arrange: Before the restart, the mail server is down. Both services are running, so Warden stops the fallback.
        var unavailableServer = new Mock<IEmailNotifier>();
        unavailableServer.Setup(e => e.SendAlertAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>())).ThrowsAsync(new IOException("SMTP down"));
        UseTargets(new FakeMonitorTarget(HealthStatus.Running), new FakeMonitorTarget(HealthStatus.Running));
        await RunUntilAsync(CreateFactory(_time, unavailableServer.Object), () => _logger.Entries.Any(e => e.Message.Contains("FALLBACK STOPPED")));

        // Act
        var factory = await CreateFactoryAfterRestartAsync(_time);
        _time.Advance(TimeSpan.FromMinutes(breakMinutes));
        await RunUntilAsync(factory, () => !_subjects.IsEmpty);

        factory = await CreateFactoryAfterRestartAsync(_time);
        var savedEmails = _checkpointStore.State?.Pairs["TestPair"].UnsentEmails;
        var lastCheck = Snapshot?.LastCheckedAt;
        await RunUntilAsync(factory, () => Snapshot?.LastCheckedAt > lastCheck);

        // Assert
        Assert.Equal(["FALLBACK STOPPED"], _subjects);
        Assert.Empty(savedEmails!);
        Assert.Contains(_logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("It tries again after its next start."));
    }
}
