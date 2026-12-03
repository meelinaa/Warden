using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using System.Net;
using System.ServiceProcess;
using Warden.Application.Configuration;
using Warden.Domain.Monitoring;
using Warden.Infrastructure.Monitoring;
using Warden.Infrastructure.Monitoring.Targets;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Infrastructure.Monitoring;

public class MonitorTargetFactoryTests
{
    private readonly Mock<ILoggerFactory> _loggerFactoryMock;
    private readonly Mock<IDockerClient> _dockerClientMock;
    private readonly Mock<IHttpClientFactory> _httpClientFactoryMock;
    private readonly StaticHttpHandler _httpHandler = new(HttpStatusCode.OK);
    private readonly FakeTimeProvider _time = new();
    private readonly List<string> _serviceNames = [];
    private readonly MonitorTargetFactory _sut;

    public MonitorTargetFactoryTests()
    {
        _loggerFactoryMock = new Mock<ILoggerFactory>();
        _loggerFactoryMock.Setup(x => x.CreateLogger(It.IsAny<string>())).Returns(Mock.Of<ILogger>());

        _dockerClientMock = new Mock<IDockerClient>();

        _httpClientFactoryMock = new Mock<IHttpClientFactory>();
        _httpClientFactoryMock.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(new HttpClient(_httpHandler));

        _sut = new MonitorTargetFactory(_loggerFactoryMock.Object, _dockerClientMock.Object, _httpClientFactoryMock.Object, _time, name =>
        {
            _serviceNames.Add(name);
            return new FakeWindowsService(TimeProvider.System, ServiceControllerStatus.Running);
        });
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

    // [C]ROSS-CHECK: All targets use the clock of Warden. Otherwise, tests could not replace it, and they would have to wait.
    [Theory]
    [InlineData("Ping")]
    [InlineData("Docker")]
    [InlineData("WindowsService")]
    public async Task Create_PassesClock_ToTarget(string type)
    {
        Assert.SkipUnless(type != "WindowsService" || OperatingSystem.IsWindows(), "Windows services only exist on Windows.");

        // Arrange: The service is running, but its URL does not answer
        var handler = new HangingHttpHandler();
        _httpClientFactoryMock.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(new HttpClient(handler));
        var containers = new Mock<IContainerOperations>();
        containers.Setup(c => c.InspectContainerAsync("test", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerInspectResponse { State = new ContainerState { Status = "running" } });
        _dockerClientMock.Setup(c => c.Containers).Returns(containers.Object);
        var target = _sut.Create(new MonitorTargetConfig { Type = type, ServiceName = "test", ContainerName = "test", HealthCheckUrl = "http://test.local" });

        // Act
        var check = target.CheckHealthAsync(CancellationToken.None);
        await handler.WaitForRequestAsync();
        _time.Advance(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(HealthStatus.Crashed, await check.WaitAsync(TimeSpan.FromSeconds(5)));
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

    // [C]ROSS-CHECK: The monitor checks exactly the service and the URL from the configuration
    [Fact]
    public async Task Create_PassesServiceNameAndUrl_ToWindowsServiceMonitor()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows services only exist on Windows.");

        // Arrange
        var config = new MonitorTargetConfig { Type = "WindowsService", ServiceName = "OrderService", HealthCheckUrl = "http://orders.test/health" };

        // Act
        await _sut.Create(config).CheckHealthAsync(CancellationToken.None);

        // Assert
        Assert.Equal(["OrderService"], _serviceNames);
        Assert.Equal(["http://orders.test/health"], _httpHandler.RequestedUrls);
    }

    // [C]ROSS-CHECK: The monitor checks exactly the container and the URL from the configuration
    [Fact]
    public async Task Create_PassesContainerNameAndUrl_ToDockerServiceMonitor()
    {
        // Arrange
        var containerNames = new List<string>();
        var containers = new Mock<IContainerOperations>();
        containers.Setup(x => x.InspectContainerAsync(Capture.In(containerNames), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerInspectResponse { State = new ContainerState { Status = "running" } });
        _dockerClientMock.Setup(x => x.Containers).Returns(containers.Object);
        var config = new MonitorTargetConfig { Type = "Docker", ContainerName = "orders", HealthCheckUrl = "http://orders.test/health" };

        // Act
        await _sut.Create(config).CheckHealthAsync(CancellationToken.None);

        // Assert
        Assert.Equal(["orders"], containerNames);
        Assert.Equal(["http://orders.test/health"], _httpHandler.RequestedUrls);
    }

    // [C]ROSS-CHECK: The monitor checks exactly the URL from the configuration
    [Fact]
    public async Task Create_PassesUrl_ToHttpPingMonitor()
    {
        // Arrange
        var config = new MonitorTargetConfig { Type = "Ping", HealthCheckUrl = "http://orders.test/health" };

        // Act
        await _sut.Create(config).CheckHealthAsync(CancellationToken.None);

        // Assert
        Assert.Equal(["http://orders.test/health"], _httpHandler.RequestedUrls);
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
