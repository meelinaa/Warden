using Microsoft.Extensions.Time.Testing;
using Moq;
using Warden.Application.Configuration;
using Warden.Application.Notifications;
using Warden.Application.Storage;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;
using Warden.Infrastructure.Monitoring.Targets;

namespace Warden.Tests.Application.Monitoring;

public class PairRunnerFactoryTests : MonitoringTests
{
    // [R]IGHT: Both thresholds are taken from the configuration
    [Fact]
    public async Task Create_UsesThresholdsFromConfiguration()
    {
        // Arrange
        var mainMock = new Mock<IMonitorTarget>();
        UseTargets(mainMock.Object, new NoOpMonitor());
        (_pair.FailureThreshold, _pair.RecoveryThreshold) = (2, 3);
        CreateFactory().Create(_pair);
        var machine = _pairManager.Get("TestPair")!;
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

    // [B]OUNDARY: Without a positive interval, a pair would be checked nonstop. The API must not show it, because it is not monitored.
    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Create_Throws_WhenIntervalIsNotPositive(int intervalSeconds)
    {
        // Arrange
        UseTargets(new NoOpMonitor(), new NoOpMonitor());
        _pair.HealthCheckIntervalSeconds = intervalSeconds;

        // Act & Assert
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateFactory().Create(_pair));
        Assert.Null(_pairManager.Get("TestPair"));
    }

    // [B]OUNDARY: If another service is configured after the restart, nothing has been reported about it yet.
    // A corrected URL changes nothing, because it is still the same service.
    [Theory]
    [InlineData("main", true)]
    [InlineData("new-main", false)]
    public async Task Create_OnlyKeepsReports_ForTheSameServices(string containerName, bool areReportsKept)
    {
        // Arrange
        var time = new FakeTimeProvider();
        _pair.Main = new MonitorTargetConfig { Type = "Docker", ContainerName = containerName, HealthCheckUrl = "http://corrected.test" };
        UseTargets(new NoOpMonitor(), new NoOpMonitor());
        _checkpointStore.State = new SavedState(time.Start, new Dictionary<string, SavedPair>
        {
            ["TestPair"] = new(new PairCheckpoint(PairState.MainDown, time.Start) { Targets = "Container main, None", IsRecoveryFailureReported = true }, [])
        });

        // Act
        (await CreateFactoryAfterRestartAsync(time)).Create(_pair);

        // Assert
        Assert.Equal(
            new PairCheckpoint(PairState.MainDown, time.Start) { Targets = $"Container {containerName}, None", IsRecoveryFailureReported = areReportsKept },
            _pairManager.Get("TestPair")!.Checkpoint);
    }

    // [E]RROR: If a pair is renamed while the mail server is down, its last emails must still arrive, with the old name
    [Fact]
    public async Task SendEmailsOfRemovedPairs_OnlySendsEmails_OfPairsThatAreNoLongerConfigured()
    {
        // Arrange
        var time = new FakeTimeProvider();
        var checkpoint = new PairCheckpoint(PairState.MainDown, time.Start);
        _checkpointStore.State = new SavedState(time.Start, new Dictionary<string, SavedPair>
        {
            ["Old name"] = new(checkpoint, [new UnsentEmail("MAIN SERVICE CRASHED", "first", time.Start), new UnsentEmail("SERVICE RECOVERED", "second", time.Start)]),
            ["testpair"] = new(checkpoint, [new UnsentEmail("REPEATED ALERTS", "not yet", time.Start)]),
            ["Without emails"] = new(checkpoint, [])
        });
        var emails = new List<(string, string, string)>();
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()))
            .Returns((string pair, string subject, string text, IReadOnlyList<string> _, EmailRecipientField _) => { emails.Add((pair, subject, text)); return Task.CompletedTask; });
        var factory = await CreateFactoryAfterRestartAsync(time);

        // Act
        factory.SendEmailsOfRemovedPairs([_pair.Name]);
        for (var i = 0; i < 500 && _checkpointStore.State.Pairs.ContainsKey("Old name"); i++)
        {
            await Task.Delay(10); // The emails are sent in the background.
            await SaveAsync();
        }

        // Assert
        Assert.Equal([("Old name", "MAIN SERVICE CRASHED", "first"), ("Old name", "SERVICE RECOVERED", "second")], emails);
        Assert.Equal((null, "not yet"), (_checkpointStore.State.Pairs["testpair"].Checkpoint, Assert.Single(_checkpointStore.State.Pairs["testpair"].UnsentEmails).Text));
        Assert.Single(_checkpointStore.State.Pairs);
    }
}
