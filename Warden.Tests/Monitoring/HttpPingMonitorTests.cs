using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using Warden.Enums;
using Warden.Monitoring;
using Xunit;

namespace Warden.Tests.Monitoring
{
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
}
