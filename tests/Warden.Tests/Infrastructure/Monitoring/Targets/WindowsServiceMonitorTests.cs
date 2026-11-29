using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using System.ServiceProcess;
using Warden.Domain.Monitoring;
using Warden.Infrastructure.Monitoring.Targets;
using Warden.Infrastructure.Monitoring.WindowsServices;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Infrastructure.Monitoring.Targets;

public class WindowsServiceMonitorTests
{
    private readonly Mock<ILogger<WindowsServiceMonitor>> _loggerMock;
    private readonly Mock<IServiceControllerWrapper> _controllerMock;
    private readonly HttpClient _httpClient;
    private readonly WindowsServiceMonitor _sut;
    private readonly FakeTimeProvider _time = new();

    public WindowsServiceMonitorTests()
    {
        _loggerMock = new Mock<ILogger<WindowsServiceMonitor>>();
        _controllerMock = new Mock<IServiceControllerWrapper>();
        _httpClient = new HttpClient(); // No health check URL

        _sut = new WindowsServiceMonitor("TestService", null, _loggerMock.Object, _httpClient, name => _controllerMock.Object);
    }

    private WindowsServiceMonitor CreateMonitor(FakeWindowsService service)
        => new("TestService", null, _loggerMock.Object, _httpClient, _ => service, _time);

    /// <summary>
    /// Moves the fake clock forward in small steps, like the monitor does when it waits for the service.
    /// </summary>
    private void Advance(TimeSpan time)
    {
        for (var passed = TimeSpan.Zero; passed < time; passed += TimeSpan.FromMilliseconds(500))
            _time.Advance(TimeSpan.FromMilliseconds(500));
    }

    // [R]IGHT: Status Running returns Running
    [Fact]
    public async Task CheckHealthAsync_ReturnsRunning_WhenServiceIsRunning()
    {
        // Arrange
        _controllerMock.Setup(c => c.Status).Returns(ServiceControllerStatus.Running);

        // Act
        var result = await _sut.CheckHealthAsync(CancellationToken.None);

        // Assert
        Assert.Equal(HealthStatus.Running, result);
    }

    // [B]OUNDARY: Status Stopped returns Stopped
    [Fact]
    public async Task CheckHealthAsync_ReturnsStopped_WhenServiceIsStopped()
    {
        // Arrange
        _controllerMock.Setup(c => c.Status).Returns(ServiceControllerStatus.Stopped);

        // Act
        var result = await _sut.CheckHealthAsync(CancellationToken.None);

        // Assert
        Assert.Equal(HealthStatus.Stopped, result);
    }

    // [E]RROR: Exception returns Crashed
    [Fact]
    public async Task CheckHealthAsync_ReturnsCrashed_OnException()
    {
        // Arrange
        _controllerMock.Setup(c => c.Status).Throws(new Exception("Access Denied"));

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
        _controllerMock.Setup(c => c.Status).Returns(ServiceControllerStatus.Running);
        var handler = new HangingHttpHandler();
        using var httpClient = new HttpClient(handler);
        using var cts = new CancellationTokenSource();
        var sut = new WindowsServiceMonitor("TestService", "http://test.local", _loggerMock.Object, httpClient, _ => _controllerMock.Object);

        // Act
        var check = sut.CheckHealthAsync(cts.Token);
        await handler.WaitForRequestAsync();
        cts.Cancel();

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
    }

    // [R]IGHT: StartAsync calls Start and Refresh until Running
    [Fact]
    public async Task StartAsync_StartsServiceAndWaitsForRunning()
    {
        // Arrange
        var currentStatus = ServiceControllerStatus.Stopped;
        _controllerMock.Setup(c => c.Status).Returns(() => currentStatus);
        _controllerMock.Setup(c => c.Start()).Callback(() => currentStatus = ServiceControllerStatus.StartPending);
        _controllerMock.Setup(c => c.Refresh()).Callback(() =>
        {
            if (currentStatus == ServiceControllerStatus.StartPending)
                currentStatus = ServiceControllerStatus.Running;
        });

        // Act
        await _sut.StartAsync(CancellationToken.None);

        // Assert
        _controllerMock.Verify(c => c.Start(), Times.Once);
        _controllerMock.Verify(c => c.Refresh(), Times.AtLeastOnce);
    }

    // [B]OUNDARY: Exactly after 30 seconds, the operation fails with a timeout instead of a cancellation
    [Theory]
    [InlineData("start", ServiceControllerStatus.Stopped, "StartPending")]
    [InlineData("stop", ServiceControllerStatus.Running, "StopPending")]
    public async Task Operation_ThrowsTimeoutException_WhenServiceHangs(string operation, ServiceControllerStatus initialStatus, string finalStatus)
    {
        // Arrange: Without the context of the test runner, the monitor continues directly when the clock moves
        SynchronizationContext.SetSynchronizationContext(null);
        var sut = CreateMonitor(new FakeWindowsService(initialStatus) { Hangs = true });

        // Act
        var task = operation == "start" ? sut.StartAsync() : sut.StopAsync();
        Advance(TimeSpan.FromSeconds(29.5));
        var completedTooEarly = task.IsCompleted;
        Advance(TimeSpan.FromSeconds(0.5));

        // Assert
        Assert.False(completedTooEarly);
        Assert.True(task.IsCompleted);
        var ex = await Assert.ThrowsAsync<System.TimeoutException>(() => task);
        Assert.Contains("'TestService'", ex.Message);
        Assert.Contains("30 seconds", ex.Message);
        Assert.Contains(finalStatus, ex.Message);
    }

    // [E]RROR: A real cancellation is still reported as a cancellation
    [Theory]
    [InlineData("start", ServiceControllerStatus.Stopped)]
    [InlineData("stop", ServiceControllerStatus.Running)]
    public async Task Operation_ThrowsOperationCanceledException_WhenCancelled(string operation, ServiceControllerStatus initialStatus)
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        var sut = CreateMonitor(new FakeWindowsService(initialStatus) { Hangs = true });

        // Act
        var task = operation == "start" ? sut.StartAsync(cts.Token) : sut.StopAsync(cts.Token);
        cts.Cancel();

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    // [R]IGHT: StopAsync calls Stop and Refresh until Stopped
    [Fact]
    public async Task StopAsync_StopsServiceAndWaitsForStopped()
    {
        // Arrange
        var currentStatus = ServiceControllerStatus.Running;
        _controllerMock.Setup(c => c.Status).Returns(() => currentStatus);
        _controllerMock.Setup(c => c.Stop()).Callback(() => currentStatus = ServiceControllerStatus.StopPending);
        _controllerMock.Setup(c => c.Refresh()).Callback(() =>
        {
            if (currentStatus == ServiceControllerStatus.StopPending)
                currentStatus = ServiceControllerStatus.Stopped;
        });

        // Act
        await _sut.StopAsync(CancellationToken.None);

        // Assert
        _controllerMock.Verify(c => c.Stop(), Times.Once);
        _controllerMock.Verify(c => c.Refresh(), Times.AtLeastOnce);
    }
}
