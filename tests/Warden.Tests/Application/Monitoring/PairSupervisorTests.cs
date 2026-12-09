using Microsoft.Extensions.Logging;
using Moq;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;
using Warden.Infrastructure.Monitoring.Targets;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Application.Monitoring;

public class PairSupervisorTests : MonitoringTests
{
    private readonly CapturingLogger<PairSupervisor> _supervisorLogger = new();
    private readonly PairSupervisor _sut;

    public PairSupervisorTests()
    {
        _sut = new PairSupervisor(CreateFactory(), _pairManager, Checkpoints!, _feed, _supervisorLogger);
    }

    private async Task StopWardenAsync(Task run)
    {
        await _stopping.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // [R]IGHT: A pair that is added in the dashboard is monitored at once, without a restart of Warden
    [Fact]
    public async Task Start_MonitorsAddedPair_WhileWardenIsRunning()
    {
        // Arrange
        UseTargets(new FakeMonitorTarget(HealthStatus.Running), new NoOpMonitor());
        var run = _sut.RunAsync(() => [], _stopping.Token);

        // Act
        _sut.Start(_pair);
        await Wait.UntilAsync(() => Snapshot?.State == PairState.Healthy);

        // Assert
        await StopWardenAsync(run);
        Assert.True(run.IsCompletedSuccessfully);
    }

    // [B]OUNDARY: Before Warden runs, a pair is not started on its own. All configured pairs are started together then, each one exactly once,
    // also if it is added at the same moment.
    [Fact]
    public async Task Start_BeforeWardenRuns_DoesNothing_AndEveryPairIsStartedOnce()
    {
        // Arrange
        UseTargets(new FakeMonitorTarget(HealthStatus.Running), new NoOpMonitor());

        // Act
        _sut.Start(_pair);
        var snapshotBeforeRun = Snapshot;
        var run = _sut.RunAsync(() => [_pair], _stopping.Token);
        _sut.Start(_pair);
        await Wait.UntilAsync(() => Snapshot?.State == PairState.Healthy);
        await StopWardenAsync(run);

        // Assert
        Assert.Null(snapshotBeforeRun);
        _targetFactoryMock.Verify(f => f.Create(_pair.Main), Moq.Times.Once);
    }

    // [R]IGHT: A removed pair is no longer monitored, and the API no longer shows it. If it is added again, it begins from the start,
    // and its history says why there is a gap.
    [Fact]
    public async Task StopAsync_EndsMonitoring_AndPairBeginsFromStartWhenAddedAgain()
    {
        // Arrange: The main service has failed, so the fallback is running
        var main = new FakeMonitorTarget(HealthStatus.Crashed) { StatusAfterStart = HealthStatus.Crashed };
        UseTargets(main, new FakeMonitorTarget(HealthStatus.Stopped));
        _pair.FailureThreshold = 1;
        _pair.AutomaticRecovery = false;
        var run = _sut.RunAsync(() => [_pair], _stopping.Token);
        await Wait.UntilAsync(() => Snapshot?.State == PairState.FallbackActive);

        // Act
        await _sut.StopAsync("testpair");
        var snapshotAfterStop = Snapshot;
        main.Status = HealthStatus.Running;
        _sut.Start(_pair);
        await Wait.UntilAsync(() => Snapshot?.State == PairState.Healthy);
        await StopWardenAsync(run);

        // Assert: Nobody checked the pair between its removal and its first check after it was added again.
        Assert.Null(snapshotAfterStop);
        var changes = History!.GetNewest("TestPair").Reverse().Select(entry => $"{entry.From} -> {entry.To}: {entry.Reason}").ToList();
        var removal = changes.IndexOf("FallbackActive -> Startup: The pair has been removed.");
        Assert.StartsWith("Startup -> Healthy: ", changes[removal + 1]);
    }

    // [B]OUNDARY: A pair that is not monitored cannot be stopped
    [Fact]
    public async Task StopAsync_DoesNothing_ForUnknownPair()
    {
        // Act
        await _sut.StopAsync("Unknown");

        // Assert
        Assert.Empty(_pairManager.GetAll());
    }

    // [E]RROR: A pair that is added later and cannot be monitored is reported. The other pairs keep running, and so does Warden.
    [Fact]
    public async Task Start_ReportsPairThatCannotBeMonitored_AndKeepsMonitoringOthers()
    {
        // Arrange
        UseTargets(new FakeMonitorTarget(HealthStatus.Running), new NoOpMonitor());
        var brokenPair = new MonitorPairConfig { Name = "Broken", Main = new MonitorTargetConfig { Type = "Ping" } };
        _targetFactoryMock.Setup(f => f.Create(brokenPair.Main)).Throws(new NotSupportedException("This target cannot be created."));
        var run = _sut.RunAsync(() => [_pair], _stopping.Token);
        await Wait.UntilAsync(() => Snapshot?.State == PairState.Healthy);

        // Act
        _sut.Start(brokenPair);
        await Wait.UntilAsync(() => _supervisorLogger.Entries.Any(e => e.Level == LogLevel.Critical));

        // Assert
        Assert.Contains("Broken", Assert.Single(_supervisorLogger.Entries).Message);
        Assert.Null(_pairManager.Get("Broken"));
        Assert.False(run.IsCompleted);
        await StopWardenAsync(run);
    }

    // [R]IGHT: If the pair is being returned to its main service, removing it ends the recovery like a stop of Warden:
    // Only the fallback keeps running, because nobody supervises the services afterwards. The history says why.
    [Fact]
    public async Task StopAsync_DuringRecovery_StopsMainAgain_AndSaysWhy()
    {
        // Arrange: The main service is being started again and is not ready yet
        var main = new FakeMonitorTarget(HealthStatus.Crashed) { StatusAfterStart = HealthStatus.StartPending };
        UseTargets(main, new FakeMonitorTarget(HealthStatus.Stopped));
        _pair.FailureThreshold = 1;
        _pair.RecoveryDelaySeconds = 1;
        var run = _sut.RunAsync(() => [_pair], _stopping.Token);
        await Wait.UntilAsync(() => Snapshot?.State == PairState.Recovering);

        // Act
        await _sut.StopAsync("TestPair");
        await StopWardenAsync(run);

        // Assert
        Assert.Equal(HealthStatus.Stopped, main.Status);
        Assert.Equal(
            ["Recovering -> FallbackActive: The pair is being removed, so Warden ends the recovery.", "FallbackActive -> Startup: The pair has been removed."],
            History!.GetNewest("TestPair").Take(2).Reverse().Select(entry => $"{entry.From} -> {entry.To}: {entry.Reason}"));
    }

    // [E]RROR: A pair that is removed just before Warden starts to monitor is not started, even if the list of pairs still contains it.
    // If it is added again, it is started.
    [Fact]
    public async Task StopAsync_BeforeWardenRuns_PreventsStart_UntilPairIsAddedAgain()
    {
        // Arrange
        UseTargets(new FakeMonitorTarget(HealthStatus.Running), new NoOpMonitor());

        // Act
        await _sut.StopAsync("TestPair");
        await StopWardenAsync(_sut.RunAsync(() => [_pair], _stopping.Token));

        // Assert
        _targetFactoryMock.Verify(f => f.Create(_pair.Main), Moq.Times.Never);
    }

    // [C]ROSS-CHECK: Adding the pair again before Warden runs cancels the removal
    [Fact]
    public async Task Start_AfterRemovalBeforeWardenRuns_StartsPair()
    {
        // Arrange
        UseTargets(new FakeMonitorTarget(HealthStatus.Running), new NoOpMonitor());
        await _sut.StopAsync("TestPair");

        // Act
        _sut.Start(_pair);
        var run = _sut.RunAsync(() => [_pair], _stopping.Token);
        await Wait.UntilAsync(() => Snapshot?.State == PairState.Healthy);

        // Assert
        await StopWardenAsync(run);
        _targetFactoryMock.Verify(f => f.Create(_pair.Main), Moq.Times.Once);
    }

    // [R]IGHT: The emails of a pair can be changed while it is monitored. The next alert uses the new emails at once, without a restart.
    [Fact]
    public async Task Alerts_UseEmailsThatWereChanged_WhileThePairIsMonitored()
    {
        // Arrange
        var main = new FakeMonitorTarget(HealthStatus.Running);
        UseTargets(main, new FakeMonitorTarget(HealthStatus.Stopped));
        _pair.FailureThreshold = 1;
        IReadOnlyList<MonitorPairConfig> pairs = [_pair];
        var recipients = new System.Collections.Concurrent.ConcurrentQueue<IReadOnlyList<string>>();
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("TestPair", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()))
            .Returns((string _, string _, string _, IReadOnlyList<string> to, EmailRecipientField _) => { recipients.Enqueue(to); return Task.CompletedTask; });
        var run = _sut.RunAsync(() => pairs, _stopping.Token);
        await Wait.UntilAsync(() => Snapshot?.State == PairState.Healthy);

        // Act
        pairs = [_pair.WithEmails(sendEmails: true, ["ops@example.com"])];
        main.Status = HealthStatus.Crashed;
        await Wait.UntilAsync(() => !recipients.IsEmpty);
        await StopWardenAsync(run);

        // Assert
        Assert.Equal(["ops@example.com"], recipients.First());
    }
}
