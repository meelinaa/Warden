using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using System.Net;
using Warden.Domain.Monitoring;
using Warden.Infrastructure.Monitoring;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Infrastructure.Monitoring;

public class HealthCheckHelperTests
{
    private readonly Mock<ILogger<IMonitorTarget>> _loggerMock;
    private readonly Mock<HttpMessageHandler> _handlerMock;
    private readonly HttpClient _httpClient;

    public HealthCheckHelperTests()
    {
        _loggerMock = new Mock<ILogger<IMonitorTarget>>();
        _handlerMock = new Mock<HttpMessageHandler>();
        _httpClient = new HttpClient(_handlerMock.Object);
    }

    // [R]IGHT: No URL configured
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CheckUrlHealthAsync_ReturnsRunning_WhenUrlIsNullOrWhiteSpace(string? url)
    {
        // Act
        var result = await HealthCheckHelper.CheckUrlHealthAsync(_loggerMock.Object, "TestContainer", url, _httpClient, CancellationToken.None);

        // Assert
        Assert.Equal(HealthStatus.Running, result);
    }

    // [R]IGHT: Valid URL returns success
    [Fact]
    public async Task CheckUrlHealthAsync_ReturnsRunning_WhenUrlReturnsSuccess()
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

        // Act
        var result = await HealthCheckHelper.CheckUrlHealthAsync(_loggerMock.Object, "TestContainer", "http://test.local", _httpClient, CancellationToken.None);

        // Assert
        Assert.Equal(HealthStatus.Running, result);
    }

    // [B]OUNDARY: Valid URL returns non-success
    [Fact]
    public async Task CheckUrlHealthAsync_ReturnsCrashed_WhenUrlReturnsNonSuccess()
    {
        // Arrange
        _handlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            )
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.InternalServerError));

        // Act
        var result = await HealthCheckHelper.CheckUrlHealthAsync(_loggerMock.Object, "TestContainer", "http://test.local", _httpClient, CancellationToken.None);

        // Assert
        Assert.Equal(HealthStatus.Crashed, result);
    }

    // [E]RROR: Exception thrown during HTTP request
    [Fact]
    public async Task CheckUrlHealthAsync_ReturnsCrashed_OnException()
    {
        // Arrange
        _handlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            )
            .ThrowsAsync(new HttpRequestException("Timeout"));

        // Act
        var result = await HealthCheckHelper.CheckUrlHealthAsync(_loggerMock.Object, "TestContainer", "http://test.local", _httpClient, CancellationToken.None);

        // Assert
        Assert.Equal(HealthStatus.Crashed, result);
    }

    // [B]OUNDARY: An HTTP timeout also ends with a cancellation, but it is a failed check
    [Fact]
    public async Task CheckUrlHealthAsync_ReturnsCrashed_OnHttpTimeout()
    {
        // Arrange
        using var httpClient = new HttpClient(new HangingHttpHandler()) { Timeout = TimeSpan.FromMilliseconds(50) };

        // Act
        var result = await HealthCheckHelper.CheckUrlHealthAsync(_loggerMock.Object, "TestContainer", "http://test.local", httpClient, CancellationToken.None);

        // Assert
        Assert.Equal(HealthStatus.Crashed, result);
    }

    // [E]RROR: A cancellation by the caller (Warden is stopping) is not a failed check
    [Fact]
    public async Task CheckUrlHealthAsync_RethrowsCancellation_WhenWardenIsStopping()
    {
        // Arrange
        var handler = new HangingHttpHandler();
        using var httpClient = new HttpClient(handler);
        using var cts = new CancellationTokenSource();

        // Act
        var check = HealthCheckHelper.CheckUrlHealthAsync(_loggerMock.Object, "TestContainer", "http://test.local", httpClient, cts.Token);
        await handler.WaitForRequestAsync();
        cts.Cancel();

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
    }
}
