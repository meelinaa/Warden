using Microsoft.Extensions.Time.Testing;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;

namespace Warden.Tests.Domain.StateMachine;

/// <summary>
/// During an outage, the whole server can be restarted as well. Windows or Docker then possibly start both services,
/// although only the fallback was running before. If both use the same port, only one of them can work.
/// </summary>
public class PairStateMachineServerRestartTests
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Some actions may happen a few checks earlier or later.
    /// </summary>
    private const int Tolerance = 6;

    /// <summary>
    /// What happens after the restart of the server.
    /// </summary>
    /// <param name="StartOrder">Which services the server starts, in this order: M for main and F for the fallback.</param>
    /// <param name="MainWorksFor">After this number of checks, main breaks. With 0, it never works, not even after another start.</param>
    /// <param name="MainStartsIn">How many checks main needs after each start until it uses its port.</param>
    /// <param name="FallbackStartsIn">The same for the fallback.</param>
    /// <param name="IsFallbackBroken">If true, the fallback never works, but still uses its port.</param>
    /// <param name="UseSamePort">If true, only one of the services can work at a time.</param>
    private sealed record Scenario(string StartOrder, int MainWorksFor, int MainStartsIn, int FallbackStartsIn, bool IsFallbackBroken, bool UseSamePort,
        PairPolicy Policy);

    /// <summary>
    /// What happened during the half hour after the restart.
    /// </summary>
    /// <param name="WorkingChecks">How often a service worked.</param>
    /// <param name="ChecksWithBoth">How often both services were running at the same time.</param>
    /// <param name="MainWorks">If true, main works at the end.</param>
    /// <param name="FallbackWorks">If true, the fallback works at the end.</param>
    private sealed record Result(int WorkingChecks, int ChecksWithBoth, bool MainWorks, bool FallbackWorks);

    private static IEnumerable<Scenario> GetScenarios()
        => from startOrder in new[] { "", "M", "F", "MF", "FM" }
           from mainWorksFor in new[] { int.MaxValue, 0, 1, 3, 100 }
           from mainStartsIn in new[] { 0, 2 }
           from fallbackStartsIn in new[] { 0, 4 }
           from isFallbackBroken in new[] { false, true }
           from useSamePort in new[] { false, true }
           from failureThreshold in new[] { 1, 3 }
           select new Scenario(startOrder, mainWorksFor, mainStartsIn, fallbackStartsIn, isFallbackBroken, useSamePort, new PairPolicy
           {
               AutomaticRecovery = !useSamePort, // The README says that the same port does not allow it, because both services are running during a recovery.
               FailureThreshold = failureThreshold,
               RecoveryThreshold = 2
           });

    private static async Task<Result> RunAsync(Scenario scenario, PairCheckpoint? checkpoint)
    {
        var time = new FakeTimeProvider();
        var port = new Port();
        var main = new Service(port) { StartsIn = scenario.MainStartsIn, IsBroken = scenario.MainWorksFor == 0 };
        var fallback = new Service(scenario.UseSamePort ? port : new Port()) { StartsIn = scenario.FallbackStartsIn, IsBroken = scenario.IsFallbackBroken };
        foreach (var service in scenario.StartOrder)
            await (service == 'M' ? main : fallback).StartAsync();

        var machine = new PairStateMachine("TestPair", main, fallback, scenario.Policy, time, checkpoint);
        var (workingChecks, checksWithBoth) = (0, 0);

        for (var check = 1; check <= 360; check++)
        {
            if (check > scenario.MainWorksFor)
                main.IsBroken = true;

            await machine.TickAsync(CancellationToken.None);
            time.Advance(CheckInterval);

            if (main.Status == HealthStatus.Running || fallback.Status == HealthStatus.Running)
                workingChecks++;
            if (main.Status != HealthStatus.Stopped && fallback.Status != HealthStatus.Stopped)
                checksWithBoth++;
        }

        return new Result(workingChecks, checksWithBoth, main.Status == HealthStatus.Running, fallback.Status == HealthStatus.Running);
    }

    // [C]ROSS-CHECK: When an earlier outage goes on, the services must not be in a worse state than without the checkpoint.
    // Without it, there would be a normal failover, which stops main and gives an unhealthy fallback a fresh start.
    // At the end, the same services must work. Before that, the outage must not be longer, and both services must not run together for longer.
    [Theory]
    [InlineData(PairState.FallbackActive, false)]
    [InlineData(PairState.FallbackActive, true)]
    [InlineData(PairState.Recovering, false)]
    [InlineData(PairState.Recovering, true)]
    public async Task ContinuedOutage_IsNeverWorseThanANewStart(PairState lastState, bool isFallbackFailureReported)
    {
        var checkpoint = new PairCheckpoint(lastState, DateTimeOffset.UnixEpoch)
        {
            IsMainStartedByWarden = lastState == PairState.Recovering,
            IsFallbackFailureReported = isFallbackFailureReported
        };
        var differences = new List<string>();

        foreach (var scenario in GetScenarios())
        {
            // Act
            var expected = await RunAsync(scenario, checkpoint: null);
            var actual = await RunAsync(scenario, checkpoint);

            // Assert
            if (actual.WorkingChecks < expected.WorkingChecks - Tolerance || actual.ChecksWithBoth > expected.ChecksWithBoth + Tolerance
                || (actual.MainWorks, actual.FallbackWorks) != (expected.MainWorks, expected.FallbackWorks))
                differences.Add($"{scenario}{Environment.NewLine}  without checkpoint: {expected}{Environment.NewLine}  with checkpoint:    {actual}");
        }

        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, [$"{differences.Count} differences:", .. differences.Take(5)]));
    }

    /// <summary>
    /// A port that only one service can use at a time.
    /// </summary>
    private sealed class Port
    {
        public Service? Owner { get; set; }
    }

    /// <summary>
    /// Tries to get the port some checks after its start. Without the port, it keeps running but does not work until it is restarted.
    /// Like for a real service, starting it has no effect if it is already running.
    /// </summary>
    private sealed class Service(Port port) : IMonitorTarget
    {
        private bool _isRunning;
        private int? _checksUntilPort; // Null once it has tried to get the port

        public int StartsIn { get; init; }

        public bool IsBroken { get; set; }

        public HealthStatus Status => !_isRunning ? HealthStatus.Stopped
            : port.Owner == this && !IsBroken ? HealthStatus.Running
            : HealthStatus.Crashed;

        public Task StartAsync(CancellationToken ct = default)
        {
            if (!_isRunning)
            {
                (_isRunning, _checksUntilPort) = (true, StartsIn);
                TryToGetPort();
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct = default)
        {
            _isRunning = false;
            if (port.Owner == this)
                port.Owner = null;

            return Task.CompletedTask;
        }

        public Task<HealthStatus> CheckHealthAsync(CancellationToken ct = default)
        {
            if (_isRunning && _checksUntilPort > 0)
            {
                _checksUntilPort--;
                TryToGetPort();
            }

            return Task.FromResult(Status);
        }

        private void TryToGetPort()
        {
            if (_checksUntilPort != 0)
                return;

            port.Owner ??= this;
            _checksUntilPort = null;
        }
    }
}
