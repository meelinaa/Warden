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
    protected readonly List<string> _repeatedFailovers = [];
    protected readonly List<StateChanged> _stateChanges = [];
    protected readonly List<string> _maintenanceChanges = [];

    protected TimeSpan Elapsed => _time.GetUtcNow() - _time.Start;

    /// <summary>
    /// All changes of the state, for example "Healthy -> Degraded".
    /// </summary>
    protected IEnumerable<string> Transitions => _stateChanges.Select(change => $"{change.From} -> {change.To}");

    protected async Task<PairStateMachine> CreateHealthyPairAsync(PairPolicy policy)
    {
        var machine = CreateNewPair(policy);
        await machine.FireAsync(PairTrigger.Initialized);
        return machine;
    }

    /// <summary>
    /// Creates a pair that has not been checked yet.
    /// </summary>
    protected PairStateMachine CreateNewPair(PairPolicy policy, PairCheckpoint? checkpoint = null, string targets = "")
    {
        var machine = new PairStateMachine("TestPair", _main, _fallback, policy, _time, checkpoint, targets);
        machine.On<PairEvent>(Record);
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
    protected Task<List<double>> RecordStartsAsync(PairStateMachine machine, FakeMonitorTarget target, double untilSecond)
        => RecordCallsAsync(machine, () => target.Starts, untilSecond);

    /// <summary>
    /// Performs ticks until the given time and returns when the target was stopped, in seconds since the beginning.
    /// </summary>
    protected Task<List<double>> RecordStopsAsync(PairStateMachine machine, FakeMonitorTarget target, double untilSecond)
        => RecordCallsAsync(machine, () => target.Stops, untilSecond);

    private async Task<List<double>> RecordCallsAsync(PairStateMachine machine, Func<int> getCalls, double untilSecond)
    {
        var seconds = new List<double>();

        while (Elapsed.TotalSeconds <= untilSecond)
        {
            var (callsBefore, second) = (getCalls(), Elapsed.TotalSeconds);
            await TickAsync(machine);
            if (getCalls() > callsBefore)
                seconds.Add(second);
        }

        return seconds;
    }

    private void Record(PairEvent pairEvent)
    {
        if (pairEvent is StateChanged change)
        {
            _stateChanges.Add(change);
            return;
        }

        var messages = pairEvent switch
        {
            MainServiceCrashed => _crashes,
            MainServiceRecovered => _mainRecoveries,
            RecoveryFailed => _failedRecoveries,
            FallbackFailed => _failures,
            FallbackRecovered => _recoveries,
            FallbackStopped => _fallbackStops,
            FallbackNotStopped => _failedFallbackStops,
            OperationFailed => _failedOperations,
            FailoverRepeated => _repeatedFailovers,
            MaintenanceChanged => _maintenanceChanges,
            StateChanged => throw new InvalidOperationException("This event has already been handled.")
        };
        messages.Add(pairEvent.Message);
    }
}
