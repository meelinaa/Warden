using Warden.Domain.Monitoring;
using Warden.Infrastructure.Monitoring.Targets;

namespace Warden.Tests.Infrastructure.Monitoring.Targets;

public class NoOpMonitorTests
{
    private readonly NoOpMonitor _sut = new();

    // [R]IGHT: A missing fallback cannot fail, so it must never cause an alert
    [Fact]
    public async Task CheckHealthAsync_AlwaysReturnsRunning()
    {
        // Act
        var result = await _sut.CheckHealthAsync(CancellationToken.None);

        // Assert
        Assert.Equal(HealthStatus.Running, result);
    }

    // [I]NVERSE: There is nothing to start or stop, so it still counts as running after a stop
    [Fact]
    public async Task StartAndStopAsync_DoNothing()
    {
        // Act
        await _sut.StartAsync();
        await _sut.StopAsync();

        // Assert
        Assert.Equal(HealthStatus.Running, await _sut.CheckHealthAsync(CancellationToken.None));
    }

    // [C]ROSS-CHECK: Warden treats it as a missing target, not as one that it could control
    [Fact]
    public void IsNone_AndIsObserveOnly()
    {
        // Act & Assert
        Assert.True(_sut.IsNone);
        Assert.True(_sut.IsObserveOnly);
    }
}
