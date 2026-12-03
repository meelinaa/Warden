using Moq;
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
}
