using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;
using Warden.Application.Notifications;
using Warden.Application.Storage;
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
    protected readonly FakeHistoryStore _historyStore = new();
    protected readonly FakeCheckpointStore _checkpointStore = new();
    protected readonly CapturingLogger<PairRunner> _logger = new();
    protected readonly StatusFeed _feed = new();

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
            .Setup(e => e.SendAlertAsync("TestPair", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()))
            .Returns((string _, string subject, string _, IReadOnlyList<string> _, EmailRecipientField _) => { _subjects.Enqueue(subject); return Task.CompletedTask; });
    }

    /// <summary>
    /// Both belong to the last factory.
    /// </summary>
    protected PairHistory? History { get; private set; }

    /// <inheritdoc cref="History"/>
    protected Checkpoints? Checkpoints { get; private set; }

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

    protected PairRunnerFactory CreateFactory(TimeProvider? time = null, IEmailNotifier? emailNotifier = null)
    {
        History = new PairHistory(_historyStore, NullLogger<PairHistory>.Instance);
        Checkpoints = new Checkpoints(_checkpointStore, NullLogger<Checkpoints>.Instance, time ?? TimeProvider.System);
        return new PairRunnerFactory(Options.Create(_settings), _targetFactoryMock.Object, _pairManager,
            emailNotifier ?? _emailNotifierMock.Object, _maintenanceMode, History, Checkpoints, _feed, _logger, time ?? TimeProvider.System);
    }

    /// <summary>
    /// Creates the factory after a restart of Warden. Everything that is known at this time has been saved before.
    /// </summary>
    protected async Task<PairRunnerFactory> CreateFactoryAfterRestartAsync(TimeProvider time)
    {
        await SaveAsync();
        var factory = CreateFactory(time);
        await History!.LoadAsync(CancellationToken.None);
        await Checkpoints!.LoadAsync(CancellationToken.None);
        return factory;
    }

    /// <summary>
    /// Saves the history and the checkpoints, like the StorageWriter.
    /// </summary>
    protected async Task SaveAsync()
    {
        await (Checkpoints?.SaveAsync() ?? Task.CompletedTask);
        await (History?.SaveAsync() ?? Task.CompletedTask);
    }
}
