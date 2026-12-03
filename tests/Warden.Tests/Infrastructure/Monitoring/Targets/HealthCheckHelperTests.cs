using Moq;
using Moq.Protected;
using System.Net;
using Warden.Domain.Monitoring;
using Warden.Infrastructure.Monitoring.Targets;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Infrastructure.Monitoring.Targets;

public class HealthCheckHelperTests
{
    private readonly Mock<HttpMessageHandler> _handlerMock;
    private readonly HttpClient _httpClient;

    public HealthCheckHelperTests()
    {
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
        var result = await HealthCheckHelper.CheckUrlHealthAsync(url, _httpClient, CancellationToken.None);

        // Assert
        Assert.Equal(new CheckReport(HealthStatus.Running), result);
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
        var result = await HealthCheckHelper.CheckUrlHealthAsync("http://test.local", _httpClient, CancellationToken.None);

        // Assert
        Assert.Equal(new CheckReport(HealthStatus.Running), result);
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
        var result = await HealthCheckHelper.CheckUrlHealthAsync("http://test.local", _httpClient, CancellationToken.None);

        // Assert
        Assert.Equal(new CheckReport(HealthStatus.Crashed, "The health check URL returned 500 (InternalServerError)."), result);
    }

    // [E]RROR: Exception thrown during HTTP request
    [Fact]
    public async Task CheckUrlHealthAsync_ReturnsCrashed_OnException()
    {
        // Arrange
        var error = new HttpRequestException("Connection refused");
        _handlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            )
            .ThrowsAsync(error);

        // Act
        var result = await HealthCheckHelper.CheckUrlHealthAsync("http://test.local", _httpClient, CancellationToken.None);

        // Assert
        Assert.Equal(new CheckReport(HealthStatus.Crashed, "The health check URL cannot be reached: Connection refused", error), result);
    }

    // [B]OUNDARY: Only the status code matters. A large or slow content must not look like a failure.
    [Theory]
    [InlineData(HttpStatusCode.OK, HealthStatus.Running)]
    [InlineData(HttpStatusCode.InternalServerError, HealthStatus.Crashed)]
    public async Task CheckUrlHealthAsync_IgnoresContent(HttpStatusCode code, HealthStatus expected)
    {
        // Arrange
        using var content = new EndlessContent();
        using var httpClient = new HttpClient(new StaticHttpHandler(code) { Content = content }) { Timeout = TimeSpan.FromMilliseconds(200) };

        // Act
        var result = await HealthCheckHelper.CheckUrlHealthAsync("http://test.local", httpClient, CancellationToken.None);

        // Assert
        Assert.Equal(expected, result.Status);
        Assert.Null(result.Error);
        Assert.True(content.IsDisposed); // Otherwise, the connection could stay open.
    }

    // [B]OUNDARY: An HTTP timeout also ends with a cancellation, but it is a failed check
    [Fact]
    public async Task CheckUrlHealthAsync_ReturnsCrashed_OnHttpTimeout()
    {
        // Arrange
        using var httpClient = new HttpClient(new HangingHttpHandler()) { Timeout = TimeSpan.FromMilliseconds(50) };

        // Act
        var result = await HealthCheckHelper.CheckUrlHealthAsync("http://test.local", httpClient, CancellationToken.None);

        // Assert
        Assert.Equal(HealthStatus.Crashed, result.Status);
        Assert.Contains("Timeout", result.Problem);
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
        var check = HealthCheckHelper.CheckUrlHealthAsync("http://test.local", httpClient, cts.Token);
        await handler.WaitForRequestAsync();
        cts.Cancel();

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
