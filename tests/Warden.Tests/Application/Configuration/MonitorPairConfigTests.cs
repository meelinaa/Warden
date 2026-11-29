using Microsoft.Extensions.Configuration;
using Warden.Application.Configuration;
using Warden.Domain.StateMachine;

namespace Warden.Tests.Application.Configuration;

public class MonitorPairConfigTests
{
    // [R]IGHT: The settings are read from the configuration and passed on to the state machine
    [Fact]
    public void ToPolicy_ReturnsSettingsFromConfiguration()
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MonitorPairs:0:Name"] = "OrderService",
                ["MonitorPairs:0:FailureThreshold"] = "5",
                ["MonitorPairs:0:RecoveryThreshold"] = "4",
                ["MonitorPairs:0:PendingTimeoutSeconds"] = "90",
                ["MonitorPairs:0:AutomaticRecovery"] = "false",
                ["MonitorPairs:0:RecoveryDelaySeconds"] = "300"
            })
            .Build();

        // Act
        var pair = Assert.Single(configuration.Get<MonitorSettings>()!.MonitorPairs);

        // Assert
        var expected = new PairPolicy
        {
            FailureThreshold = 5,
            RecoveryThreshold = 4,
            PendingTimeout = TimeSpan.FromSeconds(90),
            AutomaticRecovery = false,
            RecoveryDelay = TimeSpan.FromSeconds(300)
        };
        Assert.Equal(expected, pair.ToPolicy());
    }

    // [R]IGHT: The cooldown for alerts can be changed for all pairs
    [Theory]
    [InlineData(null, 10)]
    [InlineData("0", 0)]
    [InlineData("30", 30)]
    public void AlertCooldown_IsReadFromConfiguration(string? value, int expected)
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Smtp:Host"] = "localhost" })
            .AddInMemoryCollection(value is null ? [] : new Dictionary<string, string?> { ["AlertCooldownMinutes"] = value })
            .Build();

        // Act
        var settings = configuration.Get<MonitorSettings>()!;

        // Assert
        Assert.Equal(expected, settings.AlertCooldownMinutes);
    }

    // [B]OUNDARY: Without settings, a single failed check or a slow start must not cause a failover
    [Fact]
    public void ToPolicy_HasSafeDefaults()
    {
        // Act
        var policy = new MonitorPairConfig().ToPolicy();

        // Assert
        Assert.Equal(PairPolicy.Default, policy);
        Assert.Equal(3, policy.FailureThreshold);
        Assert.Equal(2, policy.RecoveryThreshold);
        Assert.Equal(TimeSpan.FromSeconds(60), policy.PendingTimeout);
        Assert.True(policy.AutomaticRecovery);
        Assert.Equal(TimeSpan.FromSeconds(60), policy.RecoveryDelay);
    }
}
