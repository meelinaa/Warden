using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Warden.Api.HealthChecks;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;
using Warden.Domain.StateMachine;
using Warden.Infrastructure.Monitoring.Targets;
using Warden.Tests.TestDoubles;
using Health = Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus;
using HealthStatus = Warden.Domain.Monitoring.HealthStatus;

namespace Warden.Tests.Api.HealthChecks;

public class MonitoringHealthCheckTests
{
    private readonly MonitorSettings _settings = new();
    private readonly PairManager _pairManager = new();
    private readonly FakeTimeProvider _time = new();

    /// <summary>
    /// Configures a pair that is checked every 60 seconds.
    /// </summary>
    private void Configure(string name) => _settings.MonitorPairs.Add(new MonitorPairConfig { Name = name, HealthCheckIntervalSeconds = 60 });

    private PairStateMachine Register(string name, HealthStatus mainStatus = HealthStatus.Running)
    {
        var machine = new PairStateMachine(name, new FakeMonitorTarget(mainStatus), new NoOpMonitor(), PairPolicy.Default, _time);
        _pairManager.Register(name, machine);
        return machine;
    }

    private Task<HealthCheckResult> CheckAsync()
        => new MonitoringHealthCheck(_pairManager, Options.Create(_settings), _time).CheckHealthAsync(new HealthCheckContext());

    // [R]IGHT: All pairs are monitored. A service that is down is not a problem of Warden itself.
    [Theory]
    [InlineData(HealthStatus.Running)]
    [InlineData(HealthStatus.Crashed)]
    public async Task CheckHealthAsync_IsHealthy_WhenAllPairsAreChecked(HealthStatus mainStatus)
    {
        // Arrange
        Configure("A");
        Configure("B");
        await Register("A", mainStatus).TickAsync(CancellationToken.None);
        await Register("B").TickAsync(CancellationToken.None);

        // Act
        var result = await CheckAsync();

        // Assert
        Assert.Equal((Health.Healthy, null), (result.Status, result.Description));
    }

    // [E]RROR: A pair is missing, for example because of an error at the start. The other pairs must not hide this.
    [Fact]
    public async Task CheckHealthAsync_IsUnhealthy_WhenPairsAreNotMonitored()
    {
        // Arrange
        Configure("A");
        Configure("B");
        Configure("C");
        await Register("B").TickAsync(CancellationToken.None);

        // Act
        var result = await CheckAsync();

        // Assert
        Assert.Equal(Health.Unhealthy, result.Status);
        Assert.Equal("Pair 'A' is not monitored, see the log. Pair 'C' is not monitored, see the log.", result.Description);
    }

    // [B]OUNDARY: Before the first check, Warden does not know anything about the pair
    [Fact]
    public async Task CheckHealthAsync_IsUnhealthy_BeforeFirstCheck()
    {
        // Arrange
        Configure("A");
        Register("A");

        // Act
        var result = await CheckAsync();

        // Assert
        Assert.Equal(Health.Unhealthy, result.Status);
        Assert.Equal("Pair 'A' has not been checked yet.", result.Description);
    }

    // [B]OUNDARY: Two intervals (2 minutes) plus 5 minutes, because a failover or a recovery can take some minutes.
    // After that, the monitoring must be stuck.
    [Fact]
    public async Task CheckHealthAsync_IsUnhealthy_WhenLastCheckIsTooOld()
    {
        // Arrange
        Configure("A");
        var machine = Register("A");
        await machine.TickAsync(CancellationToken.None);

        // Act & Assert
        _time.Advance(TimeSpan.FromMinutes(7));
        Assert.Equal(Health.Healthy, (await CheckAsync()).Status);

        _time.Advance(TimeSpan.FromSeconds(1));
        var result = await CheckAsync();
        Assert.Equal(Health.Unhealthy, result.Status);
        Assert.Equal("Pair 'A' was last checked at 2000-01-01 00:00:00Z.", result.Description);

        await machine.TickAsync(CancellationToken.None);
        Assert.Equal(Health.Healthy, (await CheckAsync()).Status);
    }

    // [B]OUNDARY: Without pairs, Warden is running but useless. This is a warning, not an error.
    [Fact]
    public async Task CheckHealthAsync_IsDegraded_WithoutPairs()
    {
        // Act
        var result = await CheckAsync();

        // Assert
        Assert.Equal(Health.Degraded, result.Status);
        Assert.Equal("No pairs are configured, so nothing is monitored.", result.Description);
    }
}
