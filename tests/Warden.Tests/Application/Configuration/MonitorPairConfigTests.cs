using Microsoft.Extensions.Configuration;
using Warden.Application.Configuration;

namespace Warden.Tests.Application.Configuration;

public class MonitorPairConfigTests
{
    // [R]IGHT: Thresholds are read from the configuration
    [Fact]
    public void Thresholds_AreBoundFromConfiguration()
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MonitorPairs:0:Name"] = "OrderService",
                ["MonitorPairs:0:FailureThreshold"] = "5",
                ["MonitorPairs:0:RecoveryThreshold"] = "4"
            })
            .Build();

        // Act
        var pair = Assert.Single(configuration.Get<MonitorSettings>()!.MonitorPairs);

        // Assert
        Assert.Equal(5, pair.FailureThreshold);
        Assert.Equal(4, pair.RecoveryThreshold);
    }

    // [B]OUNDARY: Without thresholds a single failed check must not cause a failover
    [Fact]
    public void Thresholds_HaveSafeDefaults()
    {
        // Act
        var pair = new MonitorPairConfig();

        // Assert
        Assert.Equal(3, pair.FailureThreshold);
        Assert.Equal(2, pair.RecoveryThreshold);
    }
}
