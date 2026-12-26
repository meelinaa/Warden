using Warden.Application.Configuration;

namespace Warden.Tests.Application.Configuration;

public class MonitorTargetConfigTests
{
    private static MonitorTargetConfig CreateConfig(string type) => new()
    {
        Type = type,
        ServiceName = "OrderService",
        ContainerName = "orders",
        HealthCheckUrl = "http://orders.test/health"
    };

    // [R]IGHT: A target only has the settings that its type needs. Upper and lower case of the type do not matter.
    [Fact]
    public void ToDefinition_ReturnsTheSettingsOfTheType()
    {
        // Act
        object?[] targets = [.. new[] { "WindowsService", "DOCKER", "ping", "None" }.Select(type => CreateConfig(type).ToDefinition().Value)];

        // Assert
        Assert.Equal(
        [
            new WindowsServiceTarget("OrderService", "http://orders.test/health"),
            new DockerTarget("orders", "http://orders.test/health"),
            new PingTarget("http://orders.test/health"),
            new NoTarget()
        ], targets);
    }

    // [C]ROSS-CHECK: The ID is saved in a file. It must not contain the URL, because this could contain a password.
    [Theory]
    [InlineData("WindowsService", "Windows service OrderService")]
    [InlineData("Docker", "Container orders")]
    [InlineData("Ping", "URL")]
    [InlineData("None", "None")]
    public void Id_IdentifiesTarget_WithoutItsUrl(string type, string expected)
    {
        Assert.Equal(expected, CreateConfig(type).ToDefinition().Id);
    }

    // [B]OUNDARY: For services and containers, the URL is optional. Without a fallback, there are no settings at all.
    [Fact]
    public void ToDefinition_OnlyNeedsRequiredSettings()
    {
        Assert.Equal(new WindowsServiceTarget("a", null), new MonitorTargetConfig { Type = "WindowsService", ServiceName = "a" }.ToDefinition().Value);
        Assert.Equal(new DockerTarget("a", null), new MonitorTargetConfig { Type = "Docker", ContainerName = "a" }.ToDefinition().Value);
        Assert.Equal(new NoTarget(), new MonitorTargetConfig { Type = "None" }.ToDefinition().Value);
    }

    // [E]RROR: Without a required setting, there is no target, and the error names this setting
    [Theory]
    [InlineData("WindowsService", nameof(MonitorTargetConfig.ServiceName))]
    [InlineData("Docker", nameof(MonitorTargetConfig.ContainerName))]
    [InlineData("Ping", nameof(MonitorTargetConfig.HealthCheckUrl))]
    public void ToDefinition_Throws_WhenARequiredSettingIsMissing(string type, string setting)
    {
        foreach (var value in new[] { null, "", " " })
        {
            // Arrange
            var config = CreateConfig(type);
            typeof(MonitorTargetConfig).GetProperty(setting)!.SetValue(config, value);

            // Act & Assert
            var ex = Assert.Throws<ArgumentException>(() => config.ToDefinition());
            Assert.Equal($"{setting} is required for the type {type}.", ex.Message);
        }
    }

    // [E]RROR: Only the exact names of the types are valid, but not their numbers
    [Theory]
    [InlineData("")]
    [InlineData("windows")]
    [InlineData("NotDockerAtAll")]
    [InlineData("1")]
    public void ToDefinition_Throws_ForUnknownType(string type)
    {
        var ex = Assert.Throws<NotSupportedException>(() => CreateConfig(type).ToDefinition());
        Assert.Contains($"'{type}' is not supported", ex.Message);
    }
}
