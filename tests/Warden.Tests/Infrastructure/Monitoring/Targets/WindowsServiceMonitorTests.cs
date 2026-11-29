using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using System.ComponentModel;
using System.Net;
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

    /// <summary>
    /// Calls StartAsync or StopAsync. Without the context of the test runner, the operation continues directly when the clock moves.
    /// </summary>
    private Task RunAsync(string operation, FakeWindowsService service, CancellationToken ct = default)
    {
        SynchronizationContext.SetSynchronizationContext(null);
        var sut = new WindowsServiceMonitor("TestService", null, _loggerMock.Object, _httpClient, _ => service, _time);
        return operation == "start" ? sut.StartAsync(ct) : sut.StopAsync(ct);
    }

    /// <summary>
    /// Moves the fake clock forward in small steps, like the monitor does when it waits for the service.
    /// </summary>
    private void Advance(TimeSpan time)
    {
        for (var passed = TimeSpan.Zero; passed < time; passed += TimeSpan.FromMilliseconds(500))
            _time.Advance(TimeSpan.FromMilliseconds(500));
    }

    // [I]NVERSE: Warden can also start and stop Windows services, not only check them
    [Fact]
    public void IsObserveOnly_IsFalse()
    {
        // Act & Assert
        Assert.False(((IMonitorTarget)_sut).IsObserveOnly);
    }

    // [R]IGHT: Every Windows status is translated. An unknown status must not be treated as harmless.
    [Theory]
    [InlineData(ServiceControllerStatus.Running, HealthStatus.Running)]
    [InlineData(ServiceControllerStatus.Stopped, HealthStatus.Stopped)]
    [InlineData(ServiceControllerStatus.Paused, HealthStatus.Paused)]
    [InlineData(ServiceControllerStatus.StartPending, HealthStatus.StartPending)]
    [InlineData(ServiceControllerStatus.StopPending, HealthStatus.StopPending)]
    [InlineData(ServiceControllerStatus.PausePending, HealthStatus.PausePending)]
    [InlineData(ServiceControllerStatus.ContinuePending, HealthStatus.ContinuePending)]
    [InlineData((ServiceControllerStatus)99, HealthStatus.Crashed)]
    public async Task CheckHealthAsync_TranslatesWindowsStatus(ServiceControllerStatus windowsStatus, HealthStatus expected)
    {
        // Arrange
        _controllerMock.Setup(c => c.Status).Returns(windowsStatus);

        // Act
        var result = await _sut.CheckHealthAsync(CancellationToken.None);

        // Assert
        Assert.Equal(expected, result);
    }

    // [B]OUNDARY: A stopped fallback is normal, so it causes neither warnings nor an entry for every check
    [Fact]
    public async Task CheckHealthAsync_LogsStoppedServiceOnce_WithoutWarning()
    {
        // Arrange
        var logger = new CapturingLogger<WindowsServiceMonitor>();
        var sut = new WindowsServiceMonitor("TestService", null, logger, _httpClient, _ => _controllerMock.Object, _time);
        _controllerMock.Setup(c => c.Status).Returns(ServiceControllerStatus.Stopped);

        // Act
        for (var i = 0; i < 10; i++)
            await sut.CheckHealthAsync(CancellationToken.None);

        // Assert
        var entry = Assert.Single(logger.Entries);
        Assert.Equal((LogLevel.Information, "Service TestService: Stopped"), (entry.Level, entry.Message));
    }

    // [R]IGHT: The log shows when a service becomes unhealthy, why, and when it is healthy again
    [Fact]
    public async Task CheckHealthAsync_LogsEveryChange()
    {
        // Arrange
        var logger = new CapturingLogger<WindowsServiceMonitor>();
        var handler = new StaticHttpHandler(HttpStatusCode.OK);
        using var httpClient = new HttpClient(handler);
        var sut = new WindowsServiceMonitor("TestService", "http://test.local", logger, httpClient, _ => _controllerMock.Object, _time);
        _controllerMock.Setup(c => c.Status).Returns(ServiceControllerStatus.Running);

        // Act
        foreach (var status in new[] { HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK })
        {
            handler.StatusCode = status;
            await sut.CheckHealthAsync(CancellationToken.None);
        }

        // Assert
        Assert.Equal(
            [
                "Service TestService: Running",
                "Service TestService: Crashed. The health check URL returned 503 (ServiceUnavailable).",
                "Service TestService: Running"
            ],
            logger.Entries.Select(e => e.Message));
    }

    // [E]RROR: An unknown status is a problem, and the log names it
    [Fact]
    public async Task CheckHealthAsync_LogsUnknownStatus()
    {
        // Arrange
        var logger = new CapturingLogger<WindowsServiceMonitor>();
        var sut = new WindowsServiceMonitor("TestService", null, logger, _httpClient, _ => _controllerMock.Object, _time);
        _controllerMock.Setup(c => c.Status).Returns((ServiceControllerStatus)99);

        // Act
        await sut.CheckHealthAsync(CancellationToken.None);

        // Assert
        var entry = Assert.Single(logger.Entries);
        Assert.Equal((LogLevel.Warning, "Service TestService: Crashed. Windows reports the unknown status 99."), (entry.Level, entry.Message));
    }

    // [E]RROR: During a long outage, the same error must not fill the log with its stack trace
    [Fact]
    public async Task CheckHealthAsync_LogsRepeatedErrorOnlyOnce()
    {
        // Arrange
        var logger = new CapturingLogger<WindowsServiceMonitor>();
        var sut = new WindowsServiceMonitor("TestService", null, logger, _httpClient, _ => _controllerMock.Object, _time);
        _controllerMock.Setup(c => c.Status).Throws(() => new InvalidOperationException("Service TestService was not found."));

        // Act
        for (var i = 0; i < 10; i++)
            await sut.CheckHealthAsync(CancellationToken.None);

        // Assert
        var entry = Assert.Single(logger.Entries);
        Assert.Equal((LogLevel.Warning, "Service TestService: Crashed. Service TestService was not found."), (entry.Level, entry.Message));
        Assert.IsType<InvalidOperationException>(entry.Exception);
    }

    // [E]RROR: Warden may try to start a disabled service every minute. The stack trace is only needed once,
    // because the error itself is also reported by the state machine.
    [Theory]
    [InlineData("start")]
    [InlineData("stop")]
    public async Task Operation_LogsStackTraceOnlyOnce(string operation)
    {
        // Arrange
        var logger = new CapturingLogger<WindowsServiceMonitor>();
        var sut = new WindowsServiceMonitor("TestService", null, logger, _httpClient, _ => _controllerMock.Object, _time);
        _controllerMock.Setup(c => c.Status).Throws(() => new InvalidOperationException("Service TestService was not found."));

        // Act
        for (var i = 0; i < 10; i++)
            await Assert.ThrowsAsync<InvalidOperationException>(() => operation == "start" ? sut.StartAsync() : sut.StopAsync());

        // Assert
        var entry = Assert.Single(logger.Entries, e => e.Exception is not null);
        Assert.Equal((LogLevel.Error, $"Service TestService: Failed to {operation}"), (entry.Level, entry.Message));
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
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.WaitAsync(TimeSpan.FromSeconds(5)));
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
        // Arrange
        var service = new FakeWindowsService(_time, initialStatus) { ChangeDuration = TimeSpan.MaxValue };

        // Act
        var task = RunAsync(operation, service);
        Advance(TimeSpan.FromSeconds(29.5));
        var completedTooEarly = task.IsCompleted;
        Advance(TimeSpan.FromSeconds(0.5));

        // Assert
        Assert.False(completedTooEarly);
        Assert.True(task.IsCompleted);
        var ex = await Assert.ThrowsAsync<System.TimeoutException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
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
        var service = new FakeWindowsService(_time, initialStatus);

        // Act
        var task = RunAsync(operation, service, cts.Token);
        cts.Cancel();

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    // [R]IGHT: A paused service still uses its ports and files, so it has to be stopped as well
    [Fact]
    public async Task StopAsync_StopsPausedService()
    {
        // Arrange
        var service = new FakeWindowsService(_time, ServiceControllerStatus.Paused);

        // Act
        var task = RunAsync("stop", service);
        Advance(TimeSpan.FromSeconds(2));

        // Assert
        Assert.True(task.IsCompleted);
        await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["Stop (Paused)"], service.Requests);
        Assert.Equal(ServiceControllerStatus.Stopped, service.Status);
    }

    // [R]IGHT: Windows cannot start a paused service, because it still counts as running. It has to be continued.
    [Fact]
    public async Task StartAsync_ContinuesPausedService()
    {
        // Arrange
        var service = new FakeWindowsService(_time, ServiceControllerStatus.Paused);

        // Act
        var task = RunAsync("start", service);
        Advance(TimeSpan.FromSeconds(2));

        // Assert
        Assert.True(task.IsCompleted);
        await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["Continue (Paused)"], service.Requests);
        Assert.Equal(ServiceControllerStatus.Running, service.Status);
    }

    // [B]OUNDARY: During a status change, a service accepts no requests. The monitor waits until the change is complete.
    [Theory]
    [InlineData("stop", ServiceControllerStatus.StartPending, ServiceControllerStatus.Running, "Stop (Running)")]
    [InlineData("stop", ServiceControllerStatus.ContinuePending, ServiceControllerStatus.Running, "Stop (Running)")]
    [InlineData("stop", ServiceControllerStatus.PausePending, ServiceControllerStatus.Paused, "Stop (Paused)")]
    [InlineData("start", ServiceControllerStatus.StopPending, ServiceControllerStatus.Stopped, "Start (Stopped)")]
    [InlineData("start", ServiceControllerStatus.PausePending, ServiceControllerStatus.Paused, "Continue (Paused)")]
    public async Task Operation_WaitsForStatusChange_BeforeSendingRequest(string operation, ServiceControllerStatus change,
        ServiceControllerStatus nextStatus, string expectedRequest)
    {
        // Arrange
        var service = new FakeWindowsService(_time, change, nextStatus);

        // Act
        var task = RunAsync(operation, service);
        Advance(TimeSpan.FromSeconds(1.5));
        var (requestsDuringChange, completedDuringChange) = (service.Requests.Count, task.IsCompleted);
        Advance(TimeSpan.FromSeconds(0.5));
        var completedBeforeResult = task.IsCompleted;
        Advance(TimeSpan.FromSeconds(2));

        // Assert
        Assert.Equal((0, false), (requestsDuringChange, completedDuringChange));
        Assert.False(completedBeforeResult);
        Assert.True(task.IsCompleted);
        await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([expectedRequest], service.Requests);
    }

    // [I]NVERSE: If the service is already changing to the right status, waiting is enough
    [Theory]
    [InlineData("stop", ServiceControllerStatus.StopPending, ServiceControllerStatus.Stopped)]
    [InlineData("start", ServiceControllerStatus.StartPending, ServiceControllerStatus.Running)]
    [InlineData("start", ServiceControllerStatus.ContinuePending, ServiceControllerStatus.Running)]
    public async Task Operation_OnlyWaits_WhenServiceIsAlreadyChanging(string operation, ServiceControllerStatus change, ServiceControllerStatus nextStatus)
    {
        // Arrange
        var service = new FakeWindowsService(_time, change, nextStatus);

        // Act
        var task = RunAsync(operation, service);
        Advance(TimeSpan.FromSeconds(1.5));
        var completedDuringChange = task.IsCompleted;
        Advance(TimeSpan.FromSeconds(0.5));

        // Assert
        Assert.False(completedDuringChange);
        Assert.True(task.IsCompleted);
        await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(service.Requests);
    }

    // [I]NVERSE: Nothing happens if the service already has the right status
    [Theory]
    [InlineData("stop", ServiceControllerStatus.Stopped)]
    [InlineData("start", ServiceControllerStatus.Running)]
    public async Task Operation_DoesNothing_WhenServiceAlreadyHasTheRightStatus(string operation, ServiceControllerStatus status)
    {
        // Arrange
        var service = new FakeWindowsService(_time, status);

        // Act
        var task = RunAsync(operation, service);

        // Assert
        Assert.True(task.IsCompleted);
        await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(service.Requests);
    }

    // [E]RROR: A service that gets stuck must not be reported as started or stopped
    [Theory]
    [InlineData("stop", ServiceControllerStatus.StartPending)]
    [InlineData("stop", ServiceControllerStatus.StopPending)]
    [InlineData("stop", ServiceControllerStatus.PausePending)]
    [InlineData("stop", ServiceControllerStatus.ContinuePending)]
    [InlineData("start", ServiceControllerStatus.StartPending)]
    [InlineData("start", ServiceControllerStatus.StopPending)]
    [InlineData("start", ServiceControllerStatus.PausePending)]
    [InlineData("start", ServiceControllerStatus.ContinuePending)]
    public async Task Operation_ThrowsTimeoutException_WhenStatusChangeHangs(string operation, ServiceControllerStatus change)
    {
        // Arrange
        var service = new FakeWindowsService(_time, change);

        // Act
        var task = RunAsync(operation, service);
        Advance(TimeSpan.FromSeconds(30));

        // Assert
        Assert.True(task.IsCompleted);
        var ex = await Assert.ThrowsAsync<System.TimeoutException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains(change.ToString(), ex.Message);
        Assert.Empty(service.Requests);
    }

    // [B]OUNDARY: Waiting for the status change must not shorten the time for stopping
    [Fact]
    public async Task StopAsync_HasFullTimeForStopping_AfterWaitingForStatusChange()
    {
        // Arrange: Starting and stopping take 25 seconds each
        var service = new FakeWindowsService(_time, ServiceControllerStatus.StartPending, ServiceControllerStatus.Running)
        {
            ChangeDuration = TimeSpan.FromSeconds(25)
        };

        // Act
        var task = RunAsync("stop", service);
        Advance(TimeSpan.FromSeconds(50));

        // Assert
        Assert.True(task.IsCompleted);
        await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ServiceControllerStatus.Stopped, service.Status);
    }

    // [E]RROR: A service that fails while starting is reported at once, not only after 30 seconds
    [Fact]
    public async Task StartAsync_FailsAtOnce_WhenServiceStopsWhileStarting()
    {
        // Arrange
        var service = new FakeWindowsService(_time, ServiceControllerStatus.Stopped) { StatusAfterStart = ServiceControllerStatus.Stopped };

        // Act
        var task = RunAsync("start", service);
        Advance(TimeSpan.FromSeconds(2));

        // Assert
        Assert.True(task.IsCompleted);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("'TestService' stopped again", ex.Message);
    }

    // [E]RROR: Windows only names the reason in the inner exception, but the alert has to show it
    [Theory]
    [InlineData("start", ServiceControllerStatus.Stopped, "Cannot start service 'TestService' on computer '.'.")]
    [InlineData("start", ServiceControllerStatus.Paused, "Cannot resume 'TestService' service on computer '.'.")]
    [InlineData("stop", ServiceControllerStatus.Running, "Cannot stop 'TestService' service on computer '.'.")]
    public async Task Operation_NamesReason_WhenWindowsRejectsRequest(string operation, ServiceControllerStatus status, string windowsMessage)
    {
        // Arrange
        var error = new InvalidOperationException(windowsMessage, new Win32Exception(5, "Access is denied."));
        _controllerMock.Setup(c => c.Status).Returns(status);
        _controllerMock.Setup(c => c.Start()).Throws(error);
        _controllerMock.Setup(c => c.Continue()).Throws(error);
        _controllerMock.Setup(c => c.Stop()).Throws(error);

        // Act
        var ex = await Record.ExceptionAsync(() => operation == "start" ? _sut.StartAsync() : _sut.StopAsync());

        // Assert
        Assert.NotNull(ex);
        Assert.Equal($"{windowsMessage} Access is denied.", ex.Message);
        Assert.Same(error, ex.InnerException);
    }

    /// <summary>
    /// Creates a service that completes every status change at once.
    /// </summary>
    private FakeWindowsService CreateFastService(ServiceControllerStatus status, params string[] runningDependents)
        => new(_time, status) { ChangeDuration = TimeSpan.Zero, RunningDependents = runningDependents };

    private WindowsServiceMonitor CreateMonitor(Dictionary<string, FakeWindowsService> services)
        => new("TestService", null, _loggerMock.Object, _httpClient, name => services[name], _time);

    // [R]IGHT: Windows stops dependent services together with the service. They are started again, but only once.
    [Fact]
    public async Task StartDependentsAsync_StartsServicesThatWereStopped()
    {
        // Arrange
        var services = new Dictionary<string, FakeWindowsService>
        {
            ["TestService"] = CreateFastService(ServiceControllerStatus.Running, "Reports", "Invoices"),
            ["Reports"] = CreateFastService(ServiceControllerStatus.Stopped),
            ["Invoices"] = CreateFastService(ServiceControllerStatus.Stopped)
        };
        var sut = CreateMonitor(services);
        await sut.StopAsync();
        await sut.StartAsync();
        var requestsBefore = services["Reports"].Requests.Count + services["Invoices"].Requests.Count;

        // Act
        await sut.StartDependentsAsync();
        await sut.StartDependentsAsync();

        // Assert
        Assert.Equal(0, requestsBefore); // The service itself may not be stable yet
        Assert.Equal(["Start (Stopped)"], services["Reports"].Requests);
        Assert.Equal(["Start (Stopped)"], services["Invoices"].Requests);
    }

    // [I]NVERSE: Someone may have stopped them on purpose in the meantime, for example during maintenance
    [Fact]
    public async Task ForgetDependents_PreventsLaterStart()
    {
        // Arrange
        var services = new Dictionary<string, FakeWindowsService>
        {
            ["TestService"] = CreateFastService(ServiceControllerStatus.Running, "Reports"),
            ["Reports"] = CreateFastService(ServiceControllerStatus.Stopped)
        };
        var sut = CreateMonitor(services);
        await sut.StopAsync();
        await sut.StartAsync();

        // Act
        ((IMonitorTarget)sut).ForgetDependents();
        await sut.StartDependentsAsync();

        // Assert
        Assert.Empty(services["Reports"].Requests);
    }

    // [I]NVERSE: Only services that were stopped together with the service are started
    [Fact]
    public async Task StartDependentsAsync_DoesNothing_WhenServiceWasNotStopped()
    {
        // Arrange
        var services = new Dictionary<string, FakeWindowsService>
        {
            ["TestService"] = CreateFastService(ServiceControllerStatus.Running, "Reports"),
            ["Reports"] = CreateFastService(ServiceControllerStatus.Stopped)
        };

        // Act
        await CreateMonitor(services).StartDependentsAsync();

        // Assert
        Assert.Empty(services["Reports"].Requests);
    }

    // [B]OUNDARY: A dependent service that is already running again, for example because it was started by hand, is left alone
    [Fact]
    public async Task StartDependentsAsync_LeavesRunningServicesAlone()
    {
        // Arrange
        var services = new Dictionary<string, FakeWindowsService>
        {
            ["TestService"] = CreateFastService(ServiceControllerStatus.Running, "Reports"),
            ["Reports"] = CreateFastService(ServiceControllerStatus.Running)
        };
        var sut = CreateMonitor(services);
        await sut.StopAsync();

        // Act
        await sut.StartDependentsAsync();

        // Assert
        Assert.Empty(services["Reports"].Requests);
    }

    // [E]RROR: One failed start must not affect the others. The error names the service and the reason. It is not repeated later,
    // because the service may have been stopped on purpose by then.
    [Fact]
    public async Task StartDependentsAsync_StartsOthersAndReportsError_WhenOneFails()
    {
        // Arrange
        var services = new Dictionary<string, FakeWindowsService>
        {
            ["TestService"] = CreateFastService(ServiceControllerStatus.Running, "Reports", "Invoices"),
            ["Reports"] = new FakeWindowsService(_time, ServiceControllerStatus.Stopped)
            {
                ChangeDuration = TimeSpan.Zero,
                StatusAfterStart = ServiceControllerStatus.Stopped
            },
            ["Invoices"] = CreateFastService(ServiceControllerStatus.Stopped)
        };
        var sut = CreateMonitor(services);
        await sut.StopAsync();

        // Act
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.StartDependentsAsync());
        await sut.StartDependentsAsync();

        // Assert
        Assert.Equal("These services depend on 'TestService' and could not be started: "
            + "Reports (Service 'Reports' stopped again while it was starting.)", ex.Message);
        Assert.Single(services["Reports"].Requests);
        Assert.Equal(["Start (Stopped)"], services["Invoices"].Requests);
    }

    // [B]OUNDARY: If the first stop fails after Windows has already stopped the dependent services, they must not be forgotten
    [Fact]
    public async Task StartDependentsAsync_RemembersServices_FromFailedStop()
    {
        // Arrange
        var service = CreateFastService(ServiceControllerStatus.Running, "Reports");
        service.ChangeDuration = TimeSpan.MaxValue;
        var services = new Dictionary<string, FakeWindowsService>
        {
            ["TestService"] = service,
            ["Reports"] = CreateFastService(ServiceControllerStatus.Stopped)
        };
        SynchronizationContext.SetSynchronizationContext(null);
        var sut = CreateMonitor(services);
        var firstStop = sut.StopAsync();
        Advance(TimeSpan.FromSeconds(30));
        Assert.True(firstStop.IsCompleted);
        await Assert.ThrowsAsync<System.TimeoutException>(() => firstStop.WaitAsync(TimeSpan.FromSeconds(5)));
        service.ChangeDuration = TimeSpan.Zero;

        // Act
        await sut.StopAsync();
        await sut.StartAsync();
        await sut.StartDependentsAsync();

        // Assert
        Assert.Equal(["Start (Stopped)"], services["Reports"].Requests);
    }

    // [E]RROR: Something else starts the service again before Warden has noticed that it has stopped. Warden does not check
    // the pair while it waits, so it must not wait until the time limit.
    [Theory]
    [InlineData(ServiceControllerStatus.StartPending)]
    [InlineData(ServiceControllerStatus.Running)]
    [InlineData(ServiceControllerStatus.Paused)]
    public async Task StopAsync_FailsAtOnce_WhenServiceIsStartedAgain(ServiceControllerStatus newStatus)
    {
        // Arrange
        var service = new FakeWindowsService(_time, ServiceControllerStatus.Running) { StatusAfterStop = newStatus };

        // Act
        var task = RunAsync("stop", service);
        Advance(service.ChangeDuration - TimeSpan.FromMilliseconds(500));
        var failedTooEarly = task.IsCompleted;
        Advance(TimeSpan.FromMilliseconds(500));

        // Assert
        Assert.False(failedTooEarly);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal($"Service 'TestService' did not stay stopped. Its status is already {newStatus} again, so something else may have started it.", ex.Message);
        Assert.Equal(["Stop (Running)"], service.Requests);
    }

    // [E]RROR: Some services never show that they are stopping. But if a service that was running is starting, it must have been stopped.
    [Fact]
    public async Task StopAsync_FailsAtOnce_WhenServiceIsStarting_WithoutStopPending()
    {
        // Arrange
        var service = new FakeWindowsService(_time, ServiceControllerStatus.Running) { ChangeDuration = TimeSpan.Zero, StatusAfterStop = ServiceControllerStatus.StartPending };

        // Act
        var task = RunAsync("stop", service);

        // Assert
        Assert.Contains("did not stay stopped", (await Assert.ThrowsAsync<InvalidOperationException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)))).Message);
    }

    // [B]OUNDARY: If a service is still running and has never shown that it is stopping, it may only be slow.
    // Warden then waits until the time limit, as for every other status change.
    [Fact]
    public async Task StopAsync_WaitsUntilTimeLimit_WhenServiceDoesNotReact()
    {
        // Arrange
        var service = new FakeWindowsService(_time, ServiceControllerStatus.Running) { ChangeDuration = TimeSpan.Zero, StatusAfterStop = ServiceControllerStatus.Running };

        // Act
        var task = RunAsync("stop", service);
        Advance(TimeSpan.FromSeconds(29.5));
        var endedTooEarly = task.IsCompleted;
        Advance(TimeSpan.FromMilliseconds(500));

        // Assert: The limit of WaitAsync causes a TimeoutException as well, so the message is important
        Assert.False(endedTooEarly);
        var ex = await Assert.ThrowsAsync<System.TimeoutException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("Service 'TestService' still has the status Running after 30 seconds.", ex.Message);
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
