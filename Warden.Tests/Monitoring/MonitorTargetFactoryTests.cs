using System;
using System.Net.Http;
using Docker.DotNet;
using Microsoft.Extensions.Logging;
using Moq;
using Warden.Models;
using Warden.Monitoring;
using Xunit;

namespace Warden.Tests.Monitoring
{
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

        // [R]IGHT: Happy Path for Windows
        [Fact]
        public void Create_ReturnsWindowsServiceMonitor_ForWindowsType()
        {
            // Arrange
            var config = new MonitorTargetConfig { Type = "windows", ServiceName = "Spooler" };

            // Act
            var result = _sut.Create(config);

            // Assert
            Assert.IsType<WindowsServiceMonitor>(result);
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
}
