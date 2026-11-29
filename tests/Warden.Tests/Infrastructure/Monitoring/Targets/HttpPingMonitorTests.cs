using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using System.Net;
using Warden.Domain.Monitoring;
using Warden.Infrastructure.Monitoring.Targets;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Infrastructure.Monitoring.Targets;

public class HttpPingMonitorTests
{
    private readonly Mock<ILogger<HttpPingMonitor>> _loggerMock;
    private readonly Mock<HttpMessageHandler> _handlerMock;
    private readonly HttpClient _httpClient;

    public HttpPingMonitorTests()
    {
        _loggerMock = new Mock<ILogger<HttpPingMonitor>>();
        _handlerMock = new Mock<HttpMessageHandler>();
        _httpClient = new HttpClient(_handlerMock.Object);
    }

    // [R]IGHT: Success Returns Running
    [Fact]
    public async Task CheckHealthAsync_ReturnsRunning_WhenStatusIsSuccess()
    {
        // Arrange
        _handlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            )
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        var sut = new HttpPingMonitor("http://test.com", _loggerMock.Object, _httpClient);

        // Act
        var result = await sut.CheckHealthAsync(CancellationToken.None);

        // Assert
        Assert.Equal(HealthStatus.Running, result);
    }

    // [B]OUNDARY: Non-success (e.g., 500) Returns Crashed
    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task CheckHealthAsync_ReturnsCrashed_WhenStatusIsNotSuccess(HttpStatusCode code)
    {
        // Arrange
        _handlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            )
            .ReturnsAsync(new HttpResponseMessage(code));

        var sut = new HttpPingMonitor("http://test.com", _loggerMock.Object, _httpClient);

        // Act
        var result = await sut.CheckHealthAsync(CancellationToken.None);

        // Assert
        Assert.Equal(HealthStatus.Crashed, result);
    }

    // [E]RROR: Exception (e.g. Network issue) Returns Crashed
    [Fact]
    public async Task CheckHealthAsync_ReturnsCrashed_OnException()
    {
        // Arrange
        _handlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            )
            .ThrowsAsync(new HttpRequestException("Network failure"));

        var sut = new HttpPingMonitor("http://test.com", _loggerMock.Object, _httpClient);

        // Act
        var result = await sut.CheckHealthAsync(CancellationToken.None);

        // Assert
        Assert.Equal(HealthStatus.Crashed, result);
    }

    // [E]RROR: During a long outage, the same error must not fill the log with its stack trace.
    // The log is saved in files, so it must not contain passwords or keys from the URL.
    [Fact]
    public async Task CheckHealthAsync_LogsRepeatedErrorOnlyOnce_WithoutSecrets()
    {
        // Arrange
        var logger = new CapturingLogger<HttpPingMonitor>();
        var sut = new HttpPingMonitor("https://user:password@test.com:8443/health?key=secret", logger, _httpClient);
        _handlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("Network failure"));

        // Act
        for (var i = 0; i < 10; i++)
            await sut.CheckHealthAsync(CancellationToken.None);

        // Assert
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Equal("https://test.com:8443/health: Crashed. The health check URL cannot be reached: Network failure", entry.Message);
        Assert.IsType<HttpRequestException>(entry.Exception);
    }

    // [B]OUNDARY: An HTTP timeout also ends with a cancellation, but it is a failed check
    [Fact]
    public async Task CheckHealthAsync_ReturnsCrashed_OnHttpTimeout()
    {
        // Arrange
        using var httpClient = new HttpClient(new HangingHttpHandler()) { Timeout = TimeSpan.FromMilliseconds(50) };
        var sut = new HttpPingMonitor("http://test.com", _loggerMock.Object, httpClient);

        // Act
        var result = await sut.CheckHealthAsync(CancellationToken.None);

        // Assert
        Assert.Equal(HealthStatus.Crashed, result);
    }

    // [E]RROR: A cancellation by the caller (Warden is stopping) is not a failed check
    [Fact]
    public async Task CheckHealthAsync_RethrowsCancellation_WhenWardenIsStopping()
    {
        // Arrange
        var handler = new HangingHttpHandler();
        using var httpClient = new HttpClient(handler);
        using var cts = new CancellationTokenSource();
        var sut = new HttpPingMonitor("http://test.com", _loggerMock.Object, httpClient);

        // Act
        var check = sut.CheckHealthAsync(cts.Token);
        await handler.WaitForRequestAsync();
        cts.Cancel();

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    // [R]IGHT: Start/Stop don't do anything but must return completed tasks
    [Fact]
    public async Task StartAndStopAsync_DoNothing()
    {
        // Arrange
        var sut = new HttpPingMonitor("http://test.com", _loggerMock.Object, _httpClient);

        // Act & Assert (Should not throw)
        await sut.StartAsync();
        await sut.StopAsync();
    }
}
