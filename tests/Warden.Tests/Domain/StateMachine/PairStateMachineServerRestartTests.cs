using Microsoft.Extensions.Time.Testing;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;

namespace Warden.Tests.Domain.StateMachine;

/// <summary>
/// During an outage, the whole server can be restarted as well. Windows or Docker then possibly start both services,
/// although only the fallback was running before. Both use the same port, so only one of them can work.
/// </summary>
public class PairStateMachineServerRestartTests
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// What happens after the restart of the server.
    /// </summary>
    /// <param name="IsMainBroken">If true, the main service never answers, not even after another start.</param>
    /// <param name="StartOrder">Which services the server starts, in this order: M for main and F for the fallback.</param>
    /// <param name="MainWorksFor">After this number of checks, the main service breaks, even if it worked before.</param>
    private sealed record Scenario(bool IsMainBroken, string StartOrder, int MainWorksFor, PairPolicy Policy);

    /// <summary>
    /// What happened during the hour after the restart.
    /// </summary>
    /// <param name="WorkingChecks">How often a service answered.</param>
    private sealed record Result(int WorkingChecks, bool IsMainRunning, bool IsFallbackRunning, HealthStatus MainStatus, HealthStatus FallbackStatus, PairState State);

    private static IEnumerable<Scenario> GetScenarios()
        => from isMainBroken in new[] { false, true }
           from startOrder in new[] { "", "M", "F", "MF", "FM" }
           from mainWorksFor in new[] { int.MaxValue, 1, 3, 100 }
           from automaticRecovery in new[] { true, false }
           from failureThreshold in new[] { 1, 3 }
           select new Scenario(isMainBroken, startOrder, mainWorksFor,
               new PairPolicy { AutomaticRecovery = automaticRecovery, FailureThreshold = failureThreshold, RecoveryThreshold = 2 });

    private static async Task<Result> RunAsync(Scenario scenario, PairCheckpoint? checkpoint)
    {
        var time = new FakeTimeProvider();
        var port = new Port();
        var main = new Service(port) { IsBroken = scenario.IsMainBroken };
        var fallback = new Service(port);
        foreach (var service in scenario.StartOrder)
            await (service == 'M' ? main : fallback).StartAsync();

        var machine = new PairStateMachine("TestPair", main, fallback, scenario.Policy, time, checkpoint);
        var workingChecks = 0;

        for (var check = 1; check <= 720; check++) // One hour
        {
            if (check > scenario.MainWorksFor)
                main.IsBroken = true;

            await machine.TickAsync(CancellationToken.None);
            time.Advance(CheckInterval);
            if (main.Status == HealthStatus.Running || fallback.Status == HealthStatus.Running)
                workingChecks++;
        }

        return new Result(workingChecks, main.IsRunning, fallback.IsRunning, main.Status, fallback.Status, machine.CurrentState);
    }

    // [C]ROSS-CHECK: When an earlier outage goes on, the services must not be in a worse state than without the checkpoint.
    // Without it, there would be a normal failover, which stops the main service and gives an unhealthy fallback a fresh start.
    [Theory]
    [InlineData(PairState.FallbackActive)]
    [InlineData(PairState.Recovering)]
    public async Task ContinuedOutage_IsNeverWorseThanANewStart(PairState lastState)
    {
        var checkpoint = new PairCheckpoint(lastState, DateTimeOffset.UnixEpoch);
        var differences = new List<string>();

        foreach (var scenario in GetScenarios())
        {
            // Act
            var expected = await RunAsync(scenario, checkpoint: null);
            var actual = await RunAsync(scenario, checkpoint);

            // Assert: A fallback that starts later may need a few more checks
            if (actual.WorkingChecks < expected.WorkingChecks - 5 || actual with { WorkingChecks = 0 } != expected with { WorkingChecks = 0 })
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
    /// A service that tries to get the port when it starts. Without the port, it keeps running but does not work until it is restarted.
    /// Like for a real service, starting it has no effect if it is already running.
    /// </summary>
    private sealed class Service(Port port) : IMonitorTarget
    {
        public bool IsBroken { get; set; }

        public bool IsRunning { get; private set; }

        public HealthStatus Status => !IsRunning ? HealthStatus.Stopped
            : port.Owner == this && !IsBroken ? HealthStatus.Running
            : HealthStatus.Crashed;

        public Task StartAsync(CancellationToken ct = default)
        {
            if (!IsRunning)
            {
                IsRunning = true;
                port.Owner ??= this;
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct = default)
        {
            IsRunning = false;
            if (port.Owner == this)
                port.Owner = null;

            return Task.CompletedTask;
        }

        public Task<HealthStatus> CheckHealthAsync(CancellationToken ct = default) => Task.FromResult(Status);
    }
}
