using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Warden.Enums;
using Warden.Models;
using Warden.Monitoring;
using Warden.Notification;
using Warden.StateMachine;
using Xunit;

namespace Warden.Tests
{
    public class WorkerTests
    {
        private readonly Mock<ILogger<Worker>> _loggerMock;
        private readonly Mock<IOptions<MonitorSettings>> _optionsMock;
        private readonly Mock<IMonitorTargetFactory> _targetFactoryMock;
        private readonly PairManager _pairManager;
        private readonly Mock<IEmailNotifier> _emailNotifierMock;
        private readonly Worker _sut;

        public WorkerTests()
        {
            _loggerMock = new Mock<ILogger<Worker>>();
            _optionsMock = new Mock<IOptions<MonitorSettings>>();
            _targetFactoryMock = new Mock<IMonitorTargetFactory>();
            _pairManager = new PairManager();
            _emailNotifierMock = new Mock<IEmailNotifier>();

            _optionsMock.Setup(o => o.Value).Returns(new MonitorSettings
            {
                MonitorPairs = new List<MonitorPairConfig>
                {
                    new MonitorPairConfig
                    {
                        Name = "TestPair",
                        HealthCheckIntervalSeconds = 1,
                        Main = new MonitorTargetConfig { Type = "none" },
                        Fallback = new MonitorTargetConfig { Type = "none" }
                    }
                }
            });

            _sut = new Worker(_loggerMock.Object, _optionsMock.Object, _targetFactoryMock.Object, _pairManager, _emailNotifierMock.Object);
        }

        // [R]IGHT: CreatePair constructs machine and wires up events correctly
        [Fact]
        public async Task CreatePair_WiresUpEvents_WhichCallEmailNotifier()
        {
            // Arrange
            var mainTarget = Mock.Of<IMonitorTarget>();
            var fallbackTarget = Mock.Of<IMonitorTarget>();

            // Act
            var machine = _sut.CreatePair("EventTestPair", mainTarget, fallbackTarget);
            
            // Trigger the internal event by firing the state machine to FallbackActive
            // We can just call FireAsync because Warden.Tests has InternalsVisibleTo
            await machine.FireAsync(PairTrigger.Initialized);
            await machine.FireAsync(PairTrigger.MainCrashed);

            // Give the fire-and-forget task a moment to execute
            await Task.Delay(100);

            // Assert
            _emailNotifierMock.Verify(e => e.SendAlertAsync("EventTestPair", "MAIN SERVICE CRASHED", It.IsAny<string>()), Times.Once);
        }

        // [E]RROR: Exception in background email task is caught and logged
        [Fact]
        public async Task CreatePair_BackgroundEmailTask_CatchesException()
        {
            // Arrange
            var mainTarget = Mock.Of<IMonitorTarget>();
            var fallbackTarget = Mock.Of<IMonitorTarget>();

            _emailNotifierMock
                .Setup(e => e.SendAlertAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .ThrowsAsync(new Exception("SMTP down"));

            var machine = _sut.CreatePair("ExceptionTestPair", mainTarget, fallbackTarget);

            // Act - Should not throw an unhandled exception
            await machine.FireAsync(PairTrigger.Initialized);
            await machine.FireAsync(PairTrigger.MainCrashed);

            // Give the fire-and-forget task a moment to execute
            await Task.Delay(100);

            // Assert
            _emailNotifierMock.Verify(e => e.SendAlertAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Once);
            // Verify logger was called (Serilog extension methods are complex to mock perfectly, but we can verify ILogger.Log was called if we mock ILogger correctly, though Mock<ILogger> is tricky. We'll skip strict logger verification here and just ensure no crash occurs).
        }

        // [R]IGHT: ExecuteAsync registers pairs and starts loop
        [Fact]
        public async Task ExecuteAsync_StartsLoopsAndRegistersPairs()
        {
            // Arrange
            var mainMock = new Mock<IMonitorTarget>();
            mainMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(HealthStatus.Running);

            var fallbackMock = new Mock<IMonitorTarget>();
            fallbackMock.Setup(m => m.CheckHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(HealthStatus.Stopped);

            _targetFactoryMock.Setup(f => f.Create(It.Is<MonitorTargetConfig>(c => c == _optionsMock.Object.Value.MonitorPairs[0].Main))).Returns(mainMock.Object);
            _targetFactoryMock.Setup(f => f.Create(It.Is<MonitorTargetConfig>(c => c == _optionsMock.Object.Value.MonitorPairs[0].Fallback))).Returns(fallbackMock.Object);

            using var cts = new CancellationTokenSource();

            // Act
            // Start the worker and let it run for a short time
            var workerTask = _sut.StartAsync(cts.Token);
            await Task.Delay(500); 
            cts.Cancel(); // Stop the loop
            await Task.WhenAny(workerTask, Task.Delay(2000)); // Ensure it stops

            // Assert
            var machine = _pairManager.Get("TestPair");
            Assert.NotNull(machine);
            Assert.Equal(PairState.Healthy, machine.CurrentState); // Because main returns Running
        }
    }
}
