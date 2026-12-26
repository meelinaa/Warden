using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Warden.Application.Configuration;
using Warden.Application.Notifications;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Application.Notifications;

public sealed class EmailCheckTests : IDisposable
{
    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    private readonly Mock<IEmailNotifier> _notifierMock = new();
    private readonly CapturingLogger<EmailCheck> _logger = new();
    private readonly ObservableTimeProvider _time = new(DateTimeOffset.UnixEpoch);
    private readonly MonitorSettings _settings = new() { MonitorPairs = [new MonitorPairConfig { Name = "Shop" }] };
    private readonly EmailCheck _sut;
    private volatile string? _error;
    private int _checks;

    public EmailCheckTests()
    {
        // Without the context of the test runner, the next check starts directly when the clock moves.
        SynchronizationContext.SetSynchronizationContext(null);

        _notifierMock.Setup(n => n.CheckConnectionAsync(It.IsAny<CancellationToken>())).Returns(() =>
        {
            Interlocked.Increment(ref _checks);
            return _error is null ? Task.CompletedTask : Task.FromException(new IOException(_error));
        });
        _sut = new EmailCheck(_notifierMock.Object, Options.Create(_settings), _logger, _time);
    }

    public void Dispose() => _sut.Dispose();

    private async Task StartAsync()
    {
        await _sut.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => _time.Waits == 1); // The first check is done, and the pause has begun
    }

    /// <summary>
    /// Moves the clock to the end of the pause. Returns how many checks there were just before the end and how many after it.
    /// </summary>
    private async Task<(int Before, int After)> WaitForPauseAsync(TimeSpan pause)
    {
        var waits = _time.Waits;
        _time.Advance(pause - Tick);
        var before = Volatile.Read(ref _checks);
        _time.Advance(Tick);
        await Wait.UntilAsync(() => _time.Waits > waits);
        return (before, Volatile.Read(ref _checks));
    }

    // [B]OUNDARY: The first check does not wait for anything, and the next ones come exactly after a day
    [Fact]
    public async Task ExecuteAsync_ChecksAtStart_AndThenOnceADay()
    {
        // Act
        await StartAsync();
        var checksAtStart = Volatile.Read(ref _checks);
        var firstDay = await WaitForPauseAsync(TimeSpan.FromDays(1));
        var secondDay = await WaitForPauseAsync(TimeSpan.FromDays(1));
        await _sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(1, checksAtStart);
        Assert.Equal((1, 2), firstDay);
        Assert.Equal((2, 3), secondDay);
    }

    // [B]OUNDARY: The pauses after failed checks grow from 5 minutes to 1 hour. After a success, they start from the beginning.
    [Fact]
    public async Task ExecuteAsync_RetriesFailedCheck_WithGrowingPauses()
    {
        // Arrange
        _error = "No connection";
        var results = new List<(int, int)>();

        // Act
        await StartAsync();
        foreach (var minutes in new[] { 5, 10, 20, 40, 60 })
            results.Add(await WaitForPauseAsync(TimeSpan.FromMinutes(minutes)));

        _error = null;
        results.Add(await WaitForPauseAsync(TimeSpan.FromMinutes(60)));
        _error = "No connection";
        results.Add(await WaitForPauseAsync(TimeSpan.FromDays(1)));
        results.Add(await WaitForPauseAsync(TimeSpan.FromMinutes(5)));
        await _sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal([(1, 2), (2, 3), (3, 4), (4, 5), (5, 6), (6, 7), (7, 8), (8, 9)], results);
    }

    // [E]RROR: The log shows the reason and how to fix it. Only a new result is logged, so a permanent error does not fill the log.
    [Fact]
    public async Task ExecuteAsync_OnlyLogsNewResults()
    {
        // Arrange
        _settings.Smtp = new SmtpSettings { Host = "mail.test", Port = 587 };

        // Act
        _error = "No connection";
        await StartAsync();
        await WaitForPauseAsync(TimeSpan.FromMinutes(5));
        _error = "Login failed";
        await WaitForPauseAsync(TimeSpan.FromMinutes(10));
        _error = null;
        await WaitForPauseAsync(TimeSpan.FromMinutes(20));
        await WaitForPauseAsync(TimeSpan.FromDays(1));
        await _sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(
            [
                (LogLevel.Error, "Warden cannot use the mail server mail.test:587, so it cannot send any alerts: No connection. Check the settings in 'Smtp'."),
                (LogLevel.Error, "Warden cannot use the mail server mail.test:587, so it cannot send any alerts: Login failed. Check the settings in 'Smtp'."),
                (LogLevel.Information, "Warden can use the mail server mail.test:587.")
            ],
            _logger.Entries.Select(e => (e.Level, e.Message)));
        Assert.Equal([true, true, false], _logger.Entries.Select(e => e.Exception is IOException));
    }

    // [B]OUNDARY: Pairs can be added in the dashboard at any time, so a wrong setting must be noticed before the first one exists
    [Fact]
    public async Task ExecuteAsync_ChecksMailServer_AlsoWithoutPairs()
    {
        // Arrange
        _settings.MonitorPairs.Clear();

        // Act
        await StartAsync();

        // Assert
        Assert.Equal(1, _checks);
        Assert.False(_sut.ExecuteTask!.IsCompleted);
    }

    // [I]NVERSE: A check that is still running does not delay the end of Warden, and this is not logged as an error
    [Fact]
    public async Task StopAsync_CancelsRunningCheck()
    {
        // Arrange: The mail server never answers
        var checkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _notifierMock.Setup(n => n.CheckConnectionAsync(It.IsAny<CancellationToken>())).Returns((CancellationToken ct) =>
        {
            checkStarted.SetResult();
            return Task.Delay(Timeout.Infinite, ct);
        });
        await _sut.StartAsync(CancellationToken.None);
        await checkStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Act
        await _sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.True(_sut.ExecuteTask!.IsCompleted);
        Assert.False(_sut.ExecuteTask.IsFaulted);
        Assert.Empty(_logger.Entries);
    }

    // [E]RROR: A check can also fail on its own just when Warden is stopped. The host would end Warden with this error,
    // although it was stopped normally.
    [Fact]
    public async Task StopAsync_IgnoresFailedCheck()
    {
        // Arrange
        var checkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _notifierMock.Setup(n => n.CheckConnectionAsync(It.IsAny<CancellationToken>())).Returns(async (CancellationToken ct) =>
        {
            checkStarted.SetResult();
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw new IOException("Connection reset");
        });
        await _sut.StartAsync(CancellationToken.None);
        await checkStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Act
        await _sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.True(_sut.ExecuteTask!.IsCompleted);
        Assert.False(_sut.ExecuteTask.IsFaulted);
        Assert.Empty(_logger.Entries);
    }
}
