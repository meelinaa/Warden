using Warden.Api.Dashboard;
using Warden.Application.Configuration;

namespace Warden.Tests.Api.Dashboard;

public class PairInputTests
{
    // [R]IGHT: A new pair has the same defaults as a pair in the settings
    [Fact]
    public void NewInput_HasDefaultsOfSettings()
    {
        // Arrange
        var defaults = new MonitorPairConfig();

        // Act
        var pair = new PairInput().ToConfig();

        // Assert
        Assert.Equal(
            (defaults.HealthCheckIntervalSeconds, defaults.FailureThreshold, defaults.RecoveryThreshold, defaults.PendingTimeoutSeconds, defaults.AutomaticRecovery, defaults.RecoveryDelaySeconds),
            (pair.HealthCheckIntervalSeconds, pair.FailureThreshold, pair.RecoveryThreshold, pair.PendingTimeoutSeconds, pair.AutomaticRecovery, pair.RecoveryDelaySeconds));
        Assert.Equal(OperatingSystem.IsWindows() ? "WindowsService" : "Docker", pair.Main.Type);
    }

    // [R]IGHT: All entered settings are kept. Spaces that nobody can see are removed.
    [Fact]
    public void ToConfig_KeepsSettings_WithoutSpaces()
    {
        // Arrange
        var input = new PairInput
        {
            Name = " Shop ",
            Main = new TargetInput { Type = "WindowsService", Name = " Shop.Main ", HealthCheckUrl = " http://localhost:5001/health " },
            Fallback = new TargetInput { Type = "Docker", Name = "shop-fallback", HealthCheckUrl = " " },
            HealthCheckIntervalSeconds = 2,
            FailureThreshold = 4,
            RecoveryThreshold = 5,
            PendingTimeoutSeconds = 90,
            AutomaticRecovery = false,
            RecoveryDelaySeconds = 120
        };

        // Act
        var pair = input.ToConfig();

        // Assert
        Assert.Equal(("Shop", 2, 4, 5, 90, false, 120),
            (pair.Name, pair.HealthCheckIntervalSeconds, pair.FailureThreshold, pair.RecoveryThreshold, pair.PendingTimeoutSeconds, pair.AutomaticRecovery, pair.RecoveryDelaySeconds));
        Assert.Equal(("WindowsService", "Shop.Main", null, "http://localhost:5001/health"), (pair.Main.Type, pair.Main.ServiceName, pair.Main.ContainerName, pair.Main.HealthCheckUrl));
        Assert.Equal(("Docker", "", "shop-fallback", null), (pair.Fallback.Type, pair.Fallback.ServiceName, pair.Fallback.ContainerName, pair.Fallback.HealthCheckUrl));
    }

    // [I]NVERSE: Only the settings of the chosen type are kept. A name or URL that was entered for another type is not saved.
    [Theory]
    [InlineData("Ping", "", null, "http://x")]
    [InlineData("None", "", null, null)]
    [InlineData("Unknown", "", null, "http://x")]
    public void ToConfig_OnlyKeepsSettingsOfType(string type, string serviceName, string? containerName, string? url)
    {
        // Arrange
        var target = new TargetInput { Type = type, Name = "something", HealthCheckUrl = "http://x" };

        // Act
        var config = target.ToConfig();

        // Assert
        Assert.Equal((type, serviceName, containerName, url), (config.Type, config.ServiceName, config.ContainerName, config.HealthCheckUrl));
    }
}
