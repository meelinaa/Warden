using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Moq;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;
using Warden.Application.Notifications;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Application.Monitoring;

/// <summary>
/// Base class for tests that monitor "TestPair". Its services and emails are not real.
/// </summary>
public abstract class MonitoringTests : IDisposable
{
    protected readonly MonitorPairConfig _pair = new()
    {
        Name = "TestPair",
        HealthCheckIntervalSeconds = 1,
        Main = new MonitorTargetConfig { Type = "none" },
        Fallback = new MonitorTargetConfig { Type = "none" }
    };
    protected readonly MonitorSettings _settings;
    protected readonly Mock<IMonitorTargetFactory> _targetFactoryMock = new();
    protected readonly Mock<IEmailNotifier> _emailNotifierMock = new();
    protected readonly FakeMaintenanceMode _maintenanceMode = new();
    protected readonly PairManager _pairManager = new();
    protected readonly CapturingLogger<PairRunner> _logger = new();

    /// <summary>
    /// The subjects of all emails in the order in which they were sent.
    /// </summary>
    protected readonly ConcurrentQueue<string> _subjects = [];

    /// <summary>
    /// Cancelled when Warden is stopped.
    /// </summary>
    protected readonly CancellationTokenSource _stopping = new();

    protected MonitoringTests()
    {
        _settings = new MonitorSettings { MonitorPairs = [_pair] };
        _emailNotifierMock
            .Setup(e => e.SendAlertAsync("TestPair", It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string _, string subject, string _) => { _subjects.Enqueue(subject); return Task.CompletedTask; });
    }

    /// <summary>
    /// The current status of the pair. Null if it is not monitored.
    /// </summary>
    protected PairSnapshot? Snapshot => _pairManager.Get("TestPair")?.Snapshot;

    public void Dispose()
    {
        _stopping.Cancel();
        _stopping.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Both services of the pair.
    /// </summary>
    protected void UseTargets(IMonitorTarget main, IMonitorTarget fallback)
    {
        _targetFactoryMock.Setup(f => f.Create(_pair.Main)).Returns(main);
        _targetFactoryMock.Setup(f => f.Create(_pair.Fallback)).Returns(fallback);
    }

    protected PairRunnerFactory CreateFactory(TimeProvider? time = null) => new(Options.Create(_settings), _targetFactoryMock.Object, _pairManager,
        _emailNotifierMock.Object, _maintenanceMode, _logger, time ?? TimeProvider.System);
}
