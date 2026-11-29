using Microsoft.Extensions.Time.Testing;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Domain.StateMachine;

/// <summary>
/// Base class for tests with a simulated pair. It has in-memory targets, a fake clock
/// and a check every 5 seconds. All notifications are recorded.
/// </summary>
public abstract class PairSimulation
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);

    protected readonly FakeMonitorTarget _main = new(HealthStatus.Running);
    protected readonly FakeMonitorTarget _fallback = new(HealthStatus.Stopped);
    protected readonly FakeTimeProvider _time = new();
    protected readonly List<string> _crashes = [];
    protected readonly List<string> _mainRecoveries = [];
    protected readonly List<string> _failedRecoveries = [];
    protected readonly List<string> _failures = [];
    protected readonly List<string> _recoveries = [];
    protected readonly List<string> _fallbackStops = [];
    protected readonly List<string> _failedFallbackStops = [];
    protected readonly List<string> _failedOperations = [];

    protected TimeSpan Elapsed => _time.GetUtcNow() - _time.Start;

    protected async Task<PairStateMachine> CreateHealthyPairAsync(PairPolicy policy)
    {
        var machine = new PairStateMachine("TestPair", _main, _fallback, policy, _time);
        machine.OnMainServiceCrashedAsync += Record(_crashes);
        machine.OnMainServiceRecoveredAsync += Record(_mainRecoveries);
        machine.OnRecoveryFailedAsync += Record(_failedRecoveries);
        machine.OnFallbackFailedAsync += Record(_failures);
        machine.OnFallbackRecoveredAsync += Record(_recoveries);
        machine.OnFallbackStoppedAsync += Record(_fallbackStops);
        machine.OnFallbackStopFailedAsync += Record(_failedFallbackStops);
        machine.OnOperationFailedAsync += Record(_failedOperations);
        await machine.FireAsync(PairTrigger.Initialized);
        return machine;
    }

    /// <summary>
    /// Lets the main service fail until the fallback takes over.
    /// </summary>
    protected async Task FailOverAsync(PairStateMachine machine)
    {
        _main.Status = HealthStatus.Crashed;
        await TickUntilAsync(machine, PairState.FallbackActive);
    }

    protected async Task TickUntilAsync(PairStateMachine machine, PairState state)
    {
        for (var i = 0; i < 1000 && machine.CurrentState != state; i++)
            await TickAsync(machine);

        Assert.Equal(state, machine.CurrentState);
    }

    protected async Task TickAsync(PairStateMachine machine, int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            await machine.TickAsync(CancellationToken.None);
            _time.Advance(CheckInterval);
        }
    }

    /// <summary>
    /// Performs ticks until the given time and returns when the target was started, in seconds since the beginning.
    /// </summary>
    protected async Task<List<double>> RecordStartsAsync(PairStateMachine machine, FakeMonitorTarget target, double untilSecond)
    {
        var starts = new List<double>();

        while (Elapsed.TotalSeconds <= untilSecond)
        {
            var (startsBefore, second) = (target.Starts, Elapsed.TotalSeconds);
            await TickAsync(machine);
            if (target.Starts > startsBefore)
                starts.Add(second);
        }

        return starts;
    }

    private static Func<PairStateMachine, string, Task> Record(List<string> messages)
        => (_, message) => { messages.Add(message); return Task.CompletedTask; };
}
