using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using System.Net;
using Warden.Domain.Monitoring;
using Warden.Infrastructure.Monitoring.Targets;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Infrastructure.Monitoring.Targets;

public class DockerServiceMonitorTests
{
    private readonly Mock<IDockerClient> _clientMock;
    private readonly Mock<IContainerOperations> _containerOpsMock;
    private readonly Mock<ILogger<DockerServiceMonitor>> _loggerMock;
    private readonly HttpClient _httpClient;
    private readonly FakeTimeProvider _time = new();
    private readonly DockerServiceMonitor _sut;

    public DockerServiceMonitorTests()
    {
        _clientMock = new Mock<IDockerClient>();
        _containerOpsMock = new Mock<IContainerOperations>();

        _clientMock.Setup(c => c.Containers).Returns(_containerOpsMock.Object);

        _loggerMock = new Mock<ILogger<DockerServiceMonitor>>();
        _httpClient = new HttpClient(); // HealthCheckUrl will be null to bypass HTTP ping

        _sut = new DockerServiceMonitor(_clientMock.Object, "test-container", null, _loggerMock.Object, _httpClient, _time);
        SetupContainer("exited");
    }

    private void SetupContainer(string status, TimeSpan? stopTimeout = null, string? health = null)
        => _containerOpsMock
            .Setup(c => c.InspectContainerAsync("test-container", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerInspectResponse
            {
                State = new ContainerState { Status = status, Health = health is null ? null : new Health { Status = health } },
                Config = new Config { StopTimeout = stopTimeout }
            });

    /// <summary>
    /// A Docker request without an answer. It only ends when its token is cancelled.
    /// </summary>
    private static Task<T> Hang<T>(CancellationToken ct)
    {
        var request = new TaskCompletionSource<T>();
        ct.Register(() => request.SetCanceled(ct));
        return request.Task;
    }

    // [R]IGHT: Every Docker status is translated. Only a failed container causes a warning, a stopped fallback is normal.
    [Theory]
    [InlineData("running", HealthStatus.Running, false)]
    [InlineData("paused", HealthStatus.Paused, false)]
    [InlineData("created", HealthStatus.Stopped, false)]
    [InlineData("exited", HealthStatus.Stopped, false)]
    [InlineData("removing", HealthStatus.Stopped, false)]
    [InlineData("restarting", HealthStatus.Crashed, true)]
    [InlineData("dead", HealthStatus.Crashed, true)]
    [InlineData("something new", HealthStatus.Crashed, true)]
    public async Task CheckHealthAsync_TranslatesDockerStatus(string dockerStatus, HealthStatus expected, bool expectWarning)
    {
        // Arrange
        var logger = new CapturingLogger<DockerServiceMonitor>();
        var sut = new DockerServiceMonitor(_clientMock.Object, "test-container", null, logger, _httpClient);
        SetupContainer(dockerStatus);

        // Act
        var result = await sut.CheckHealthAsync(CancellationToken.None);

        // Assert
        Assert.Equal(expected, result);
        Assert.Equal(expectWarning, logger.Entries.Any(e => e.Level >= LogLevel.Warning));
    }

    // [R]IGHT: If the container has its own Docker health check, its result counts
    [Theory]
    [InlineData(null, HealthStatus.Running)]
    [InlineData("none", HealthStatus.Running)]
    [InlineData("healthy", HealthStatus.Running)]
    [InlineData("starting", HealthStatus.StartPending)]
    [InlineData("unhealthy", HealthStatus.Crashed)]
    public async Task CheckHealthAsync_UsesDockerHealthCheck(string? dockerHealth, HealthStatus expected)
    {
        // Arrange
        SetupContainer("running", health: dockerHealth);

        // Act
        var result = await _sut.CheckHealthAsync(CancellationToken.None);

        // Assert
        Assert.Equal(expected, result);
    }

    // [C]ROSS-CHECK: Both checks must succeed, the one from Docker and the one for the configured URL
    [Theory]
    [InlineData("healthy", HttpStatusCode.OK, HealthStatus.Running)]
    [InlineData("healthy", HttpStatusCode.ServiceUnavailable, HealthStatus.Crashed)]
    [InlineData("unhealthy", HttpStatusCode.OK, HealthStatus.Crashed)]
    public async Task CheckHealthAsync_ChecksDockerHealthAndUrl(string dockerHealth, HttpStatusCode urlResponse, HealthStatus expected)
    {
        // Arrange
        using var httpClient = new HttpClient(new StaticHttpHandler(urlResponse));
        var sut = new DockerServiceMonitor(_clientMock.Object, "test-container", "http://test.local", _loggerMock.Object, httpClient);
        SetupContainer("running", health: dockerHealth);

        // Act
        var result = await sut.CheckHealthAsync(CancellationToken.None);

        // Assert
        Assert.Equal(expected, result);
    }

    // [E]RROR: During a long outage, the same error must not fill the log with its stack trace
    [Fact]
    public async Task CheckHealthAsync_LogsRepeatedErrorOnlyOnce()
    {
        // Arrange
        var logger = new CapturingLogger<DockerServiceMonitor>();
        var sut = new DockerServiceMonitor(_clientMock.Object, "test-container", null, logger, _httpClient, _time);
        _containerOpsMock
            .Setup(c => c.InspectContainerAsync("test-container", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("Docker daemon is not reachable"));

        // Act
        for (var i = 0; i < 10; i++)
            await sut.CheckHealthAsync(CancellationToken.None);

        // Assert
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Equal("Container test-container: Crashed. Docker daemon is not reachable", entry.Message);
        Assert.IsType<TimeoutException>(entry.Exception);
    }

    // [E]RROR: Warden may try to start a missing container every minute. The stack trace is only needed once,
    // because the error itself is also reported by the state machine.
    [Theory]
    [InlineData("start")]
    [InlineData("stop")]
    public async Task Operation_LogsStackTraceOnlyOnce(string operation)
    {
        // Arrange
        var logger = new CapturingLogger<DockerServiceMonitor>();
        var sut = new DockerServiceMonitor(_clientMock.Object, "test-container", null, logger, _httpClient, _time);
        _containerOpsMock
            .Setup(c => c.InspectContainerAsync("test-container", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("Docker daemon is not reachable"));

        // Act
        for (var i = 0; i < 10; i++)
            await Assert.ThrowsAnyAsync<Exception>(() => operation == "start" ? sut.StartAsync(default) : sut.StopAsync(default));

        // Assert
        var entry = Assert.Single(logger.Entries, e => e.Exception is not null);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Equal($"Container test-container: Failed to {operation}", entry.Message);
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

    // [B]OUNDARY: If Docker hangs, the check fails after exactly 10 seconds. Docker.DotNet would wait 100 seconds
    // for each check, so the failover would come much too late.
    [Fact]
    public async Task CheckHealthAsync_ReturnsCrashed_WhenDockerDoesNotAnswer()
    {
        // Arrange
        SynchronizationContext.SetSynchronizationContext(null);
        _containerOpsMock
            .Setup(c => c.InspectContainerAsync("test-container", It.IsAny<CancellationToken>()))
            .Returns((string _, CancellationToken ct) => Hang<ContainerInspectResponse>(ct));

        // Act
        var task = _sut.CheckHealthAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(10) - TimeSpan.FromTicks(1));
        var completedTooEarly = task.IsCompleted;
        _time.Advance(TimeSpan.FromTicks(1));

        // Assert
        Assert.False(completedTooEarly);
        Assert.True(task.IsCompleted);
        Assert.Equal(HealthStatus.Crashed, await task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    // [E]RROR: When Warden is stopping, it does not wait for Docker. This is not a failed check.
    [Fact]
    public async Task CheckHealthAsync_RethrowsCancellation_WhenWardenIsStoppingWhileDockerHangs()
    {
        // Arrange
        SynchronizationContext.SetSynchronizationContext(null);
        _containerOpsMock
            .Setup(c => c.InspectContainerAsync("test-container", It.IsAny<CancellationToken>()))
            .Returns((string _, CancellationToken ct) => Hang<ContainerInspectResponse>(ct));
        using var cts = new CancellationTokenSource();

        // Act
        var task = _sut.CheckHealthAsync(cts.Token);
        cts.Cancel();

        // Assert
        Assert.True(task.IsCompleted);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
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

    // [B]OUNDARY: Docker kills a container after its stop timeout. Warden must wait longer, or the fallback starts too early.
    [Theory]
    [InlineData(null, 60)] // Docker's default is 10 seconds, or 30 for Windows containers
    [InlineData(0, 30)]
    [InlineData(45, 75)]
    [InlineData(-1, 60)] // Docker would wait forever
    public async Task StopAsync_WaitsLongerThanContainerMayTakeToStop(int? stopTimeoutSeconds, int expectedLimitSeconds)
    {
        // Arrange
        SynchronizationContext.SetSynchronizationContext(null);
        SetupContainer("running", stopTimeoutSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null);
        _containerOpsMock
            .Setup(c => c.StopContainerAsync("test-container", It.IsAny<ContainerStopParameters>(), It.IsAny<CancellationToken>()))
            .Returns((string _, ContainerStopParameters _, CancellationToken ct) => Hang<bool>(ct));

        // Act
        var task = _sut.StopAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(expectedLimitSeconds) - TimeSpan.FromTicks(1));
        var completedTooEarly = task.IsCompleted;
        _time.Advance(TimeSpan.FromTicks(1));

        // Assert
        Assert.False(completedTooEarly);
        Assert.True(task.IsCompleted);
        var ex = await Assert.ThrowsAsync<Exception>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("test-container", ex.Message);
        Assert.Contains($"no answer from Docker within {expectedLimitSeconds} seconds", ex.Message);
    }

    // [I]NVERSE: The container's own stop timeout stays in effect, for example to let a database write its data
    [Fact]
    public async Task StopAsync_DoesNotOverrideStopTimeoutOfContainer()
    {
        // Arrange
        SetupContainer("running", TimeSpan.FromMinutes(2));

        // Act
        await _sut.StopAsync(CancellationToken.None);

        // Assert
        _containerOpsMock.Verify(c => c.StopContainerAsync("test-container",
            It.Is<ContainerStopParameters>(p => p.WaitBeforeKillSeconds == null), It.IsAny<CancellationToken>()), Times.Once);
    }

    // [I]NVERSE: A container that does not exist cannot run, so there is nothing to stop
    [Fact]
    public async Task StopAsync_Succeeds_WhenContainerDoesNotExist()
    {
        // Arrange
        var error = new DockerContainerNotFoundException(HttpStatusCode.NotFound, "No such container");
        _containerOpsMock
            .Setup(c => c.InspectContainerAsync("test-container", It.IsAny<CancellationToken>()))
            .ThrowsAsync(error);
        _containerOpsMock
            .Setup(c => c.StopContainerAsync("test-container", It.IsAny<ContainerStopParameters>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(error);

        // Act
        var ex = await Record.ExceptionAsync(() => _sut.StopAsync(CancellationToken.None));

        // Assert
        Assert.Null(ex);
    }

    // [E]RROR: If Docker does not answer at all, starting and stopping end with a clear error
    [Theory]
    [InlineData("start")]
    [InlineData("stop")]
    public async Task Operation_FailsAfter30Seconds_WhenDockerDoesNotAnswer(string operation)
    {
        // Arrange
        SynchronizationContext.SetSynchronizationContext(null);
        _containerOpsMock
            .Setup(c => c.InspectContainerAsync("test-container", It.IsAny<CancellationToken>()))
            .Returns((string _, CancellationToken ct) => Hang<ContainerInspectResponse>(ct));

        // Act
        var task = operation == "start" ? _sut.StartAsync(CancellationToken.None) : _sut.StopAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(30) - TimeSpan.FromTicks(1));
        var completedTooEarly = task.IsCompleted;
        _time.Advance(TimeSpan.FromTicks(1));

        // Assert
        Assert.False(completedTooEarly);
        Assert.True(task.IsCompleted);
        var ex = await Assert.ThrowsAsync<Exception>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("no answer from Docker within 30 seconds", ex.Message);
    }

    // [B]OUNDARY: The start itself is limited as well
    [Fact]
    public async Task StartAsync_FailsAfter30Seconds_WhenStartHangs()
    {
        // Arrange
        SynchronizationContext.SetSynchronizationContext(null);
        _containerOpsMock
            .Setup(c => c.StartContainerAsync("test-container", It.IsAny<ContainerStartParameters>(), It.IsAny<CancellationToken>()))
            .Returns((string _, ContainerStartParameters _, CancellationToken ct) => Hang<bool>(ct));

        // Act
        var task = _sut.StartAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(30));

        // Assert
        Assert.True(task.IsCompleted);
        var ex = await Assert.ThrowsAsync<Exception>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("no answer from Docker within 30 seconds", ex.Message);
    }

    // [I]NVERSE: When Warden is stopping, a switch that has already begun is completed
    [Theory]
    [InlineData("start")]
    [InlineData("stop")]
    public async Task Operation_IsNotAborted_WhenWardenIsStopping(string operation)
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var tokens = new List<CancellationToken>();
        _containerOpsMock
            .Setup(c => c.StartContainerAsync("test-container", It.IsAny<ContainerStartParameters>(), It.IsAny<CancellationToken>()))
            .Callback((string _, ContainerStartParameters _, CancellationToken ct) => tokens.Add(ct))
            .ReturnsAsync(true);
        _containerOpsMock
            .Setup(c => c.StopContainerAsync("test-container", It.IsAny<ContainerStopParameters>(), It.IsAny<CancellationToken>()))
            .Callback((string _, ContainerStopParameters _, CancellationToken ct) => tokens.Add(ct))
            .ReturnsAsync(true);

        // Act
        await (operation == "start" ? _sut.StartAsync(cts.Token) : _sut.StopAsync(cts.Token));

        // Assert
        Assert.False(Assert.Single(tokens).IsCancellationRequested);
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
