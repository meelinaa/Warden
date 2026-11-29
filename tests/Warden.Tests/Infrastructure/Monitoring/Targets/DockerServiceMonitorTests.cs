using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging;
using Moq;
using System.Net;
using Warden.Domain.Monitoring;
using Warden.Infrastructure.Monitoring.Targets;

namespace Warden.Tests.Infrastructure.Monitoring.Targets;

public class DockerServiceMonitorTests
{
    private readonly Mock<IDockerClient> _clientMock;
    private readonly Mock<IContainerOperations> _containerOpsMock;
    private readonly Mock<ILogger<DockerServiceMonitor>> _loggerMock;
    private readonly HttpClient _httpClient;
    private readonly DockerServiceMonitor _sut;

    public DockerServiceMonitorTests()
    {
        _clientMock = new Mock<IDockerClient>();
        _containerOpsMock = new Mock<IContainerOperations>();

        _clientMock.Setup(c => c.Containers).Returns(_containerOpsMock.Object);

        _loggerMock = new Mock<ILogger<DockerServiceMonitor>>();
        _httpClient = new HttpClient(); // HealthCheckUrl will be null to bypass HTTP ping

        _sut = new DockerServiceMonitor(_clientMock.Object, "test-container", null, _loggerMock.Object, _httpClient);
        SetupContainer("exited");
    }

    private void SetupContainer(string status)
        => _containerOpsMock
            .Setup(c => c.InspectContainerAsync("test-container", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerInspectResponse { State = new ContainerState { Status = status } });

    // [R]IGHT: Status "running" returns Running
    [Fact]
    public async Task CheckHealthAsync_ReturnsRunning_WhenContainerIsRunning()
    {
        // Arrange
        var response = new ContainerInspectResponse
        {
            State = new ContainerState { Status = "running" }
        };
        _containerOpsMock
            .Setup(c => c.InspectContainerAsync("test-container", It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        // Act
        var result = await _sut.CheckHealthAsync(CancellationToken.None);

        // Assert
        Assert.Equal(HealthStatus.Running, result);
    }

    // [B]OUNDARY: Status "paused" returns Paused
    [Fact]
    public async Task CheckHealthAsync_ReturnsPaused_WhenContainerIsPaused()
    {
        // Arrange
        var response = new ContainerInspectResponse
        {
            State = new ContainerState { Status = "paused" }
        };
        _containerOpsMock
            .Setup(c => c.InspectContainerAsync("test-container", It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        // Act
        var result = await _sut.CheckHealthAsync(CancellationToken.None);

        // Assert
        Assert.Equal(HealthStatus.Paused, result);
    }

    // [B]OUNDARY: Status "exited" returns Stopped
    [Fact]
    public async Task CheckHealthAsync_ReturnsStopped_WhenContainerIsExited()
    {
        // Arrange
        var response = new ContainerInspectResponse
        {
            State = new ContainerState { Status = "exited" }
        };
        _containerOpsMock
            .Setup(c => c.InspectContainerAsync("test-container", It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        // Act
        var result = await _sut.CheckHealthAsync(CancellationToken.None);

        // Assert
        Assert.Equal(HealthStatus.Stopped, result);
    }

    public static TheoryData<Exception> DockerErrors => new()
    {
        new DockerContainerNotFoundException(HttpStatusCode.NotFound, "No such container: test-container"),
        new DockerApiException(HttpStatusCode.InternalServerError, "server error"),
        new TimeoutException("Docker daemon is not reachable")
    };

    // [E]RROR: A missing container or an unreachable Docker daemon is a failed check, not an exception
    [Theory]
    [MemberData(nameof(DockerErrors), DisableDiscoveryEnumeration = true)]
    public async Task CheckHealthAsync_ReturnsCrashed_OnDockerError(Exception error)
    {
        // Arrange
        _containerOpsMock
            .Setup(c => c.InspectContainerAsync("test-container", It.IsAny<CancellationToken>()))
            .ThrowsAsync(error);

        // Act
        var result = await _sut.CheckHealthAsync(CancellationToken.None);

        // Assert
        Assert.Equal(HealthStatus.Crashed, result);
    }

    // [E]RROR: A cancellation by the caller (Warden is stopping) is not a failed check
    [Fact]
    public async Task CheckHealthAsync_RethrowsCancellation_WhenWardenIsStopping()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        _containerOpsMock
            .Setup(c => c.InspectContainerAsync("test-container", It.IsAny<CancellationToken>()))
            .Returns((string _, CancellationToken ct) => Task.FromCanceled<ContainerInspectResponse>(ct));

        // Act & Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sut.CheckHealthAsync(cts.Token));
    }

    // [R]IGHT: StartAsync calls StartContainerAsync
    [Fact]
    public async Task StartAsync_CallsStartContainerAsync()
    {
        // Arrange
        _containerOpsMock
            .Setup(c => c.StartContainerAsync("test-container", It.IsAny<ContainerStartParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // Act
        await _sut.StartAsync(CancellationToken.None);

        // Assert
        _containerOpsMock.Verify(c => c.StartContainerAsync("test-container", It.IsAny<ContainerStartParameters>(), It.IsAny<CancellationToken>()), Times.Once);
        _containerOpsMock.Verify(c => c.UnpauseContainerAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // [R]IGHT: Docker refuses to start a paused container, so it has to be unpaused instead
    [Fact]
    public async Task StartAsync_UnpausesPausedContainer()
    {
        // Arrange
        SetupContainer("paused");

        // Act
        await _sut.StartAsync(CancellationToken.None);

        // Assert
        _containerOpsMock.Verify(c => c.UnpauseContainerAsync("test-container", It.IsAny<CancellationToken>()), Times.Once);
        _containerOpsMock.Verify(c => c.StartContainerAsync(It.IsAny<string>(), It.IsAny<ContainerStartParameters>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // [E]RROR: The message contains the cause, because it is also used in the alert mail
    [Fact]
    public async Task StartAsync_ThrowsWithCause_WhenDockerFails()
    {
        // Arrange
        _containerOpsMock
            .Setup(c => c.StartContainerAsync("test-container", It.IsAny<ContainerStartParameters>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DockerContainerNotFoundException(HttpStatusCode.NotFound, "No such container"));

        // Act
        var ex = await Assert.ThrowsAsync<Exception>(() => _sut.StartAsync(CancellationToken.None));

        // Assert
        Assert.Contains("test-container", ex.Message);
        Assert.Contains("No such container", ex.Message);
        Assert.IsType<DockerContainerNotFoundException>(ex.InnerException);
    }

    // [E]RROR: The message contains the cause
    [Fact]
    public async Task StopAsync_ThrowsWithCause_WhenDockerFails()
    {
        // Arrange
        _containerOpsMock
            .Setup(c => c.StopContainerAsync("test-container", It.IsAny<ContainerStopParameters>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DockerApiException(HttpStatusCode.InternalServerError, "permission denied"));

        // Act
        var ex = await Assert.ThrowsAsync<Exception>(() => _sut.StopAsync(CancellationToken.None));

        // Assert
        Assert.Contains("test-container", ex.Message);
        Assert.Contains("permission denied", ex.Message);
        Assert.IsType<DockerApiException>(ex.InnerException);
    }

    // [R]IGHT: StopAsync calls StopContainerAsync
    [Fact]
    public async Task StopAsync_CallsStopContainerAsync()
    {
        // Arrange
        _containerOpsMock
            .Setup(c => c.StopContainerAsync("test-container", It.IsAny<ContainerStopParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // Act
        await _sut.StopAsync(CancellationToken.None);

        // Assert
        _containerOpsMock.Verify(c => c.StopContainerAsync("test-container", It.IsAny<ContainerStopParameters>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
