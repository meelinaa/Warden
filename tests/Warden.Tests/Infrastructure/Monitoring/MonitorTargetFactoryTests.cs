using Docker.DotNet;
using Microsoft.Extensions.Logging;
using Moq;
using Warden.Application.Configuration;
using Warden.Domain.Monitoring;
using Warden.Infrastructure.Monitoring;
using Warden.Infrastructure.Monitoring.Targets;

namespace Warden.Tests.Infrastructure.Monitoring;

public class MonitorTargetFactoryTests
{
    private readonly Mock<ILoggerFactory> _loggerFactoryMock;
    private readonly Mock<IDockerClient> _dockerClientMock;
    private readonly Mock<IHttpClientFactory> _httpClientFactoryMock;
    private readonly MonitorTargetFactory _sut;

    public MonitorTargetFactoryTests()
    {
        _loggerFactoryMock = new Mock<ILoggerFactory>();
        _loggerFactoryMock.Setup(x => x.CreateLogger(It.IsAny<string>())).Returns(Mock.Of<ILogger>());

        _dockerClientMock = new Mock<IDockerClient>();

        _httpClientFactoryMock = new Mock<IHttpClientFactory>();
        _httpClientFactoryMock.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(new HttpClient());

        _sut = new MonitorTargetFactory(_loggerFactoryMock.Object, _dockerClientMock.Object, _httpClientFactoryMock.Object);
    }

    // [C]ROSS-CHECK: Only the type None stands for a missing fallback
    [Theory]
    [InlineData("Docker", false)]
    [InlineData("Ping", false)]
    [InlineData("None", true)]
    public void Create_SetsIsNone_OnlyForNone(string type, bool expected)
    {
        // Act
        var target = _sut.Create(new MonitorTargetConfig { Type = type, ContainerName = "test", HealthCheckUrl = "http://test.local" });

        // Assert
        Assert.Equal(expected, target.IsNone);
    }

    // [R]IGHT: Happy Path for Windows. Other operating systems have no Windows services, so they report a clear error.
    [Fact]
    public void Create_ReturnsWindowsServiceMonitor_OnlyOnWindows()
    {
        // Arrange
        var config = new MonitorTargetConfig { Type = "windowsservice", ServiceName = "Spooler" };

        // Act
        IMonitorTarget? target = null;
        var ex = Record.Exception(() => target = _sut.Create(config));

        // Assert
        if (OperatingSystem.IsWindows())
            Assert.IsType<WindowsServiceMonitor>(target);
        else
            Assert.Contains("only available on Windows", Assert.IsType<PlatformNotSupportedException>(ex).Message);
    }

    // [R]IGHT: Happy Path for Docker
    [Fact]
    public void Create_ReturnsDockerServiceMonitor_ForDockerType()
    {
        // Arrange
        var config = new MonitorTargetConfig { Type = "docker", ContainerName = "nginx" };

        // Act
        var result = _sut.Create(config);

        // Assert
        Assert.IsType<DockerServiceMonitor>(result);
    }

    // [R]IGHT: Happy Path for Ping
    [Fact]
    public void Create_ReturnsHttpPingMonitor_ForPingType()
    {
        // Arrange
        var config = new MonitorTargetConfig { Type = "ping", HealthCheckUrl = "http://test.com" };

        // Act
        var result = _sut.Create(config);

        // Assert
        Assert.IsType<HttpPingMonitor>(result);
    }

    // [R]IGHT: Happy Path for None
    [Fact]
    public void Create_ReturnsNoOpMonitor_ForNoneType()
    {
        // Arrange
        var config = new MonitorTargetConfig { Type = "none" };

        // Act
        var result = _sut.Create(config);

        // Assert
        Assert.IsType<NoOpMonitor>(result);
    }

    // [R]IGHT: Warden only controls Windows services and Docker containers, it can only check the other types
    [Theory]
    [InlineData("Docker", false)]
    [InlineData("Ping", true)]
    [InlineData("None", true)]
    public void Create_ReturnsObserveOnlyTarget_WhenWardenCannotControlIt(string type, bool expected)
    {
        // Arrange
        var config = new MonitorTargetConfig { Type = type, HealthCheckUrl = "http://localhost" };

        // Act
        var target = _sut.Create(config);

        // Assert
        Assert.Equal(expected, target.IsObserveOnly);
    }

    // [E]RROR: Ping without URL
    [Fact]
    public void Create_ThrowsArgumentException_ForPingWithoutUrl()
    {
        // Arrange
        var config = new MonitorTargetConfig { Type = "ping" }; // HealthCheckUrl is null

        // Act & Assert
        var ex = Assert.Throws<ArgumentException>(() => _sut.Create(config));
        Assert.Contains("HealthCheckUrl is required", ex.Message);
    }

    // [E]RROR: Only the exact names are valid, not every name that contains "docker" or "windows"
    [Theory]
    [InlineData("NotDockerAtAll")]
    [InlineData("windows")]
    public void Create_ThrowsNotSupportedException_ForSimilarTypeName(string type)
    {
        // Arrange
        var config = new MonitorTargetConfig { Type = type, ServiceName = "Spooler", ContainerName = "nginx" };

        // Act & Assert
        Assert.Throws<NotSupportedException>(() => _sut.Create(config));
    }

    // [E]RROR: Unknown type
    [Fact]
    public void Create_ThrowsNotSupportedException_ForUnknownType()
    {
        // Arrange
        var config = new MonitorTargetConfig { Type = "unknown" };

        // Act & Assert
        var ex = Assert.Throws<NotSupportedException>(() => _sut.Create(config));
        Assert.Contains("is not supported", ex.Message);
    }
}
