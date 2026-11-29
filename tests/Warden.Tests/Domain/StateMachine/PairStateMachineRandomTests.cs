using Microsoft.Extensions.Time.Testing;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;

namespace Warden.Tests.Domain.StateMachine;

/// <summary>
/// Simulates random outages to find combinations that nobody has thought of. Every scenario has a fixed number,
/// so a failure can be repeated at any time.
/// </summary>
public class PairStateMachineRandomTests
{
    private const int Scenarios = 1000;
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);

    // [C]ROSS-CHECK: Whatever happens, Warden never stops a service that is needed. Once everything works again, the pair recovers.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RandomOutages_NeverBreakSafetyRules_AndPairRecovers(bool automaticRecovery)
    {
        for (var scenario = 0; scenario < Scenarios; scenario++)
        {
            try
            {
                await RunScenarioAsync(new Random(scenario), automaticRecovery);
            }
            catch (Exception ex)
            {
                Assert.Fail($"Scenario {scenario} failed: {ex}");
            }
        }
    }

    private static async Task RunScenarioAsync(Random random, bool automaticRecovery)
    {
        // Arrange
        var policy = new PairPolicy
        {
            FailureThreshold = random.Next(1, 5),
            RecoveryThreshold = random.Next(1, 4),
            RecoveryDelay = TimeSpan.FromSeconds(random.Next(1, 300)),
            AutomaticRecovery = automaticRecovery
        };
        var time = new FakeTimeProvider();
        var main = new RandomTarget(random, RandomTarget.AnyStatus(random));
        var fallback = new RandomTarget(random, RandomTarget.AnyStatus(random));
        var machine = new PairStateMachine("TestPair", main, fallback, policy, time);

        // Act: Anything can happen at first, then both services work as they should
        for (var i = 0; i < 300; i++)
        {
            main.ChangeRandomly();
            fallback.ChangeRandomly();
            await TickAsync();

            if (random.Next(50) == 0)
                await RestartWardenAsync();

            if (random.Next(50) == 0)
                await ToggleMaintenanceAsync();
        }

        if (machine.CurrentState == PairState.Maintenance)
            await ToggleMaintenanceAsync();

        main.StopMisbehaving();
        fallback.StopMisbehaving();
        for (var i = 0; i < 1500; i++) // More than two hours, so even the longest pause between two attempts has passed
            await TickAsync();

        // Assert
        if (automaticRecovery || machine.CurrentState == PairState.Healthy)
        {
            Assert.Equal(PairState.Healthy, machine.CurrentState);
            Assert.Equal((HealthStatus.Running, HealthStatus.Stopped), (main.Status, fallback.Status));
        }
        else
        {
            // Nobody has started the main service by hand, so the fallback still replaces it.
            Assert.Equal(PairState.FallbackActive, machine.CurrentState);
            Assert.Equal(HealthStatus.Running, fallback.Status);
        }

        async Task RestartWardenAsync()
        {
            await EndSupervisionAsync(() => machine.ShutDownAsync());
            machine = new PairStateMachine("TestPair", main, fallback, policy, time);
        }

        Task ToggleMaintenanceAsync()
            => EndSupervisionAsync(() => machine.SetMaintenanceAsync(machine.CurrentState != PairState.Maintenance));

        async Task EndSupervisionAsync(Func<Task> action)
        {
            main.Calls.Clear();
            fallback.Calls.Clear();

            await action();

            var context = $"fallback: {machine.LastFallbackHealth}, calls: {string.Join(", ", main.Calls)} / {string.Join(", ", fallback.Calls)}";
            Assert.False(main.Calls.Contains("Start") || fallback.Calls.Count > 0, $"Something unexpected happened at the end. {context}");
            Assert.False(main.Calls.Contains("Stop") && machine.LastFallbackHealth != HealthStatus.Running, $"Possibly nothing is running. {context}");
        }

        async Task TickAsync()
        {
            main.Calls.Clear();
            fallback.Calls.Clear();
            var stateBefore = machine.CurrentState;

            await machine.TickAsync(CancellationToken.None);
            time.Advance(CheckInterval);

            var mainIsHealthy = machine.LastMainHealth == HealthStatus.Running;
            var fallbackIsHealthy = machine.LastFallbackHealth == HealthStatus.Running;
            var context = $"{stateBefore} -> {machine.CurrentState}, main: {machine.LastMainHealth} ({string.Join(", ", main.Calls)}), "
                + $"fallback: {machine.LastFallbackHealth} ({string.Join(", ", fallback.Calls)})";
            Assert.False(mainIsHealthy && main.Calls.Contains("Stop"), $"Stopped a healthy main service. {context}");
            Assert.False(!mainIsHealthy && fallbackIsHealthy && fallback.Calls.Contains("Stop"), $"Stopped a fallback that is needed. {context}");
            Assert.False(stateBefore == PairState.Maintenance && main.Calls.Count + fallback.Calls.Count > 0, $"Disturbed the maintenance. {context}");
            Assert.False(!automaticRecovery && main.Calls.Contains("Start"), $"Started the main service although this is turned off. {context}");
        }
    }

    /// <summary>
    /// A service that can fail in every way. Starting and stopping it does not always work.
    /// </summary>
    private sealed class RandomTarget(Random random, HealthStatus status) : IMonitorTarget
    {
        private static readonly HealthStatus[] AllStatuses = Enum.GetValues<HealthStatus>();
        private bool _misbehaves = true;

        public HealthStatus Status { get; private set; } = status;

        public List<string> Calls { get; } = [];

        public static HealthStatus AnyStatus(Random random) => AllStatuses[random.Next(AllStatuses.Length)];

        /// <summary>
        /// Sometimes, the service fails, gets stuck, recovers on its own or is started or stopped by hand.
        /// </summary>
        public void ChangeRandomly()
        {
            if (random.Next(10) == 0)
                Status = AnyStatus(random);
        }

        /// <summary>
        /// From now on, the service can be started and stopped. Changes that were still running are completed.
        /// </summary>
        public void StopMisbehaving()
        {
            _misbehaves = false;
            Status = Status switch
            {
                HealthStatus.StartPending or HealthStatus.ContinuePending => HealthStatus.Running,
                HealthStatus.StopPending => HealthStatus.Stopped,
                HealthStatus.PausePending => HealthStatus.Paused,
                _ => Status
            };
        }

        public Task StartAsync(CancellationToken ct = default) => ChangeStatusAsync("Start", HealthStatus.Running);

        public Task StopAsync(CancellationToken ct = default) => ChangeStatusAsync("Stop", HealthStatus.Stopped);

        public Task<HealthStatus> CheckHealthAsync(CancellationToken ct = default)
            => _misbehaves && random.Next(20) == 0
                ? Task.FromException<HealthStatus>(new Exception("check failed"))
                : Task.FromResult(Status);

        private Task ChangeStatusAsync(string call, HealthStatus newStatus)
        {
            Calls.Add(call);

            switch (_misbehaves ? random.Next(4) : 0)
            {
                case 1: // Nothing happens, but there is an error
                    return Task.FromException(new Exception($"{call} failed"));
                case 2: // Something else happens
                    Status = AnyStatus(random);
                    return Task.CompletedTask;
                case 3: // Something else happens, and there is an error
                    Status = AnyStatus(random);
                    return Task.FromException(new Exception($"{call} failed"));
                default:
                    Status = newStatus;
                    return Task.CompletedTask;
            }
        }
    }
}
