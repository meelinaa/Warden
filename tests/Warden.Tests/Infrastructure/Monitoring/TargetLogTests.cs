using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Warden.Domain.Monitoring;
using Warden.Infrastructure.Monitoring;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Infrastructure.Monitoring;

public class TargetLogTests
{
    private readonly CapturingLogger<TargetLogTests> _logger = new();
    private readonly FakeTimeProvider _time = new();
    private readonly TargetLog _sut;

    public TargetLogTests() => _sut = new TargetLog(_logger, "Service A", _time);

    private static CheckReport Running => new(HealthStatus.Running);

    private static CheckReport Failed(string problem) => new(HealthStatus.Crashed, problem, new InvalidOperationException(problem));

    /// <summary>
    /// All entries with their level. A "+" at the end stands for a stack trace.
    /// </summary>
    private IEnumerable<string> Entries => _logger.Entries.Select(e => $"{e.Level}: {e.Message}{(e.Exception is null ? "" : " +")}");

    // [R]IGHT: The first result shows how Warden found the target. Only a problem is a warning.
    [Theory]
    [InlineData(HealthStatus.Running)]
    [InlineData(HealthStatus.Stopped)]
    [InlineData(HealthStatus.Paused)]
    [InlineData(HealthStatus.StartPending)]
    public void WriteCheck_LogsFirstResult(HealthStatus status)
    {
        // Act
        _sut.WriteCheck(new CheckReport(status));

        // Assert
        Assert.Equal([$"Information: Service A: {status}"], Entries);
    }

    // [R]IGHT: Every change is logged, also if only the problem has changed
    [Fact]
    public void WriteCheck_LogsEveryChange()
    {
        // Act
        _sut.WriteCheck(Running);
        _sut.WriteCheck(Running);
        _sut.WriteCheck(Failed("Problem 1"));
        _sut.WriteCheck(Failed("Problem 1"));
        _sut.WriteCheck(Failed("Problem 2"));
        _sut.WriteCheck(new CheckReport(HealthStatus.Stopped));
        _sut.WriteCheck(new CheckReport(HealthStatus.Stopped));
        _sut.WriteCheck(Running);

        // Assert
        Assert.Equal(
            [
                "Information: Service A: Running",
                "Warning: Service A: Crashed. Problem 1 +",
                "Warning: Service A: Crashed. Problem 2 +",
                "Information: Service A: Stopped",
                "Information: Service A: Running"
            ],
            Entries);
    }

    // [B]OUNDARY: A lasting problem is repeated once per hour, so the latest log file always shows it
    [Fact]
    public void WriteCheck_RepeatsLastingProblemOncePerHour()
    {
        // Arrange
        _sut.WriteCheck(Failed("Problem"));

        // Act & Assert
        _time.Advance(TimeSpan.FromMinutes(60) - TimeSpan.FromTicks(1));
        _sut.WriteCheck(Failed("Problem"));
        Assert.Single(Entries);

        _time.Advance(TimeSpan.FromTicks(1));
        _sut.WriteCheck(Failed("Problem"));
        Assert.Equal(2, Entries.Count());

        _time.Advance(TimeSpan.FromMinutes(59));
        _sut.WriteCheck(Failed("Problem"));
        Assert.Equal(["Warning: Service A: Crashed. Problem +", "Warning: Service A: Crashed. Problem +"], Entries);
    }

    // [I]NVERSE: Without a problem, nothing has to be repeated. Otherwise, a healthy system would also fill the log.
    [Theory]
    [InlineData(HealthStatus.Running)]
    [InlineData(HealthStatus.Stopped)]
    public void WriteCheck_DoesNotRepeatNormalResult(HealthStatus status)
    {
        // Act
        for (var hour = 0; hour < 48; hour++)
        {
            _sut.WriteCheck(new CheckReport(status));
            _time.Advance(TimeSpan.FromHours(1));
        }

        // Assert
        Assert.Single(Entries);
    }

    // [E]RROR: An unstable target keeps changing. Every change is logged, but not always with the same long stack trace.
    [Fact]
    public void WriteCheck_LogsStackTraceOncePerHour_ForUnstableTarget()
    {
        // Act
        for (var i = 0; i < 2; i++)
        {
            _sut.WriteCheck(Failed("Problem 1"));
            _sut.WriteCheck(Failed("Problem 2"));
            _sut.WriteCheck(Running);
        }

        _time.Advance(TimeSpan.FromHours(1));
        _sut.WriteCheck(Failed("Problem 1"));

        // Assert
        Assert.Equal(
            [
                "Warning: Service A: Crashed. Problem 1 +",
                "Warning: Service A: Crashed. Problem 2 +",
                "Information: Service A: Running",
                "Warning: Service A: Crashed. Problem 1",
                "Warning: Service A: Crashed. Problem 2",
                "Information: Service A: Running",
                "Warning: Service A: Crashed. Problem 1 +"
            ],
            Entries);
    }

    // [B]OUNDARY: The hour begins with the first problem, not when Warden was started or with an older problem
    [Fact]
    public void WriteCheck_StartsNewHour_WithNextProblem()
    {
        // Arrange
        _sut.WriteCheck(Failed("Problem 1"));
        _time.Advance(TimeSpan.FromMinutes(90));
        _sut.WriteCheck(Failed("Problem 2"));

        // Act
        _time.Advance(TimeSpan.FromMinutes(59));
        _sut.WriteCheck(Failed("Problem 2"));

        // Assert
        Assert.Equal(["Warning: Service A: Crashed. Problem 1 +", "Warning: Service A: Crashed. Problem 2 +"], Entries);
    }

    // [E]RROR: A repeated error of an operation is logged once per hour, but a different one at once
    [Fact]
    public void WriteError_LogsSameErrorOncePerHour()
    {
        // Act
        _sut.WriteError("start", new InvalidOperationException("Problem 1"));
        _sut.WriteError("start", new InvalidOperationException("Problem 1"));
        _sut.WriteError("stop", new InvalidOperationException("Problem 1"));
        _sut.WriteError("start", new InvalidOperationException("Problem 2"));
        _time.Advance(TimeSpan.FromHours(1));
        _sut.WriteError("start", new InvalidOperationException("Problem 1"));

        // Assert
        Assert.Equal(
            [
                "Error: Service A: Failed to start +",
                "Error: Service A: Failed to stop +",
                "Error: Service A: Failed to start +",
                "Error: Service A: Failed to start +"
            ],
            Entries);
    }
}
