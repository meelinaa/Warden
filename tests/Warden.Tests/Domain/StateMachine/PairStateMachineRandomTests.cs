using Microsoft.Extensions.Time.Testing;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;
using Warden.Tests.TestDoubles;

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
    // Warden and the whole server can be restarted at any time, and Warden can also crash. If it continues from its last checkpoint,
    // the admin always knows whether there is an outage, but is never informed twice. Without a checkpoint, Warden begins from the start.
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task RandomOutages_NeverBreakSafetyRules_AndPairRecovers(bool automaticRecovery, bool usesCheckpoints)
    {
        for (var scenario = 0; scenario < Scenarios; scenario++)
        {
            try
            {
                await RunScenarioAsync(new Random(scenario), automaticRecovery, usesCheckpoints);
            }
            catch (Exception ex)
            {
                Assert.Fail($"Scenario {scenario} failed: {ex}");
            }
        }
    }

    private static async Task RunScenarioAsync(Random random, bool automaticRecovery, bool usesCheckpoints)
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
        var admin = new Admin();
        PairCheckpoint? saved = null;
        var machine = CreateMachine(checkpoint: null);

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
            // Nobody has started the main service by hand, so the fallback still replaces it. If it has never been stable
            // and hangs, Warden does not restart it, but the admin knows about it.
            Assert.Equal(PairState.FallbackActive, machine.CurrentState);
            Assert.True(fallback.Status == HealthStatus.Running || admin.KnowsFailedFallback, $"Nobody knows that the fallback does not work ({fallback.Status}).");
        }

        PairStateMachine CreateMachine(PairCheckpoint? checkpoint)
        {
            var newMachine = new PairStateMachine("TestPair", main, fallback, policy, time, checkpoint);
            newMachine.On<PairAlert>(_ => saved = newMachine.Checkpoint); // Before its email is sent, every alert is saved with the current state.
            newMachine.On<PairEvent>(admin.Learn);
            return newMachine;
        }

        async Task RestartWardenAsync()
        {
            var isCrash = random.Next(2) == 0;
            if (!isCrash)
            {
                await EndSupervisionAsync(() => machine.ShutDownAsync());
                saved = machine.Checkpoint;
            }

            var isServerRestarted = random.Next(2) == 0;
            if (isServerRestarted)
            {
                main.RestartServer();
                fallback.RestartServer();
            }

            if (!usesCheckpoints)
                admin = new Admin(); // Everything is reported again.

            machine = CreateMachine(usesCheckpoints ? saved : null);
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
            if (random.Next(2) == 0)
                saved = machine.Checkpoint; // Otherwise, Warden crashes before this check is saved, or the disk is full.

            var mainIsHealthy = machine.LastMainHealth == HealthStatus.Running;
            var fallbackIsHealthy = machine.LastFallbackHealth == HealthStatus.Running;
            var context = $"{stateBefore} -> {machine.CurrentState}, main: {machine.LastMainHealth} ({string.Join(", ", main.Calls)}), "
                + $"fallback: {machine.LastFallbackHealth} ({string.Join(", ", fallback.Calls)})";
            Assert.False(mainIsHealthy && main.Calls.Contains("Stop"), $"Stopped a healthy main service. {context}");
            Assert.False(!mainIsHealthy && fallbackIsHealthy && fallback.Calls.Contains("Stop"), $"Stopped a fallback that is needed. {context}");
            Assert.False(stateBefore == PairState.Maintenance && main.Calls.Count + fallback.Calls.Count > 0, $"Disturbed the maintenance. {context}");
            Assert.False(!automaticRecovery && main.Calls.Contains("Start"), $"Started the main service although this is turned off. {context}");

            Assert.True(admin.Mistake is null, $"{admin.Mistake} {context}");
            if (machine.CurrentState != PairState.Maintenance)
            {
                var isOutage = machine.CurrentState is PairState.FallbackActive or PairState.MainDown or PairState.Recovering;
                Assert.True(isOutage == admin.KnowsOutage, $"The admin {(admin.KnowsOutage ? "still thinks" : "does not know")} that there is an outage. {context}");
            }
        }
    }

    /// <summary>
    /// Remembers what the admin knows, and whether the admin is informed again about the same problem or about the end of an unknown one.
    /// </summary>
    private sealed class Admin
    {
        private bool _knowsFailedRecovery;
        private bool _knowsFailedStop;
        private bool _knowsMaintenance;

        public bool KnowsOutage { get; private set; }

        public bool KnowsFailedFallback { get; private set; }

        /// <summary>
        /// The first mistake. An assertion would have no effect here, because the state machine catches all errors of its handlers.
        /// </summary>
        public string? Mistake { get; private set; }

        public void Learn(PairEvent pairEvent)
        {
            switch (pairEvent)
            {
                case MainServiceCrashed:
                    Check(!KnowsOutage, "The outage is already known.");
                    ForgetProblems();
                    KnowsOutage = true;
                    break;

                case MainServiceRecovered:
                    Check(KnowsOutage, "The outage is not known.");
                    KnowsOutage = false;
                    break;

                case RecoveryFailed when pairEvent.Message.EndsWith("Further failed attempts are only logged."):
                    Check(!_knowsFailedRecovery, "The failed recovery is already known.");
                    _knowsFailedRecovery = true;
                    break;

                case RecoveryFailed:
                    _knowsFailedRecovery = true; // Someone has started the main service by hand, so this may be reported more than once.
                    break;

                case FallbackFailed:
                    Check(!KnowsFailedFallback, "The failed fallback is already known.");
                    KnowsFailedFallback = true;
                    break;

                case FallbackRecovered:
                    Check(KnowsFailedFallback, "The failed fallback is not known.");
                    KnowsFailedFallback = false;
                    break;

                case FallbackNotStopped:
                    Check(!_knowsFailedStop, "The fallback that cannot be stopped is already known.");
                    _knowsFailedStop = true;
                    break;

                case FallbackStopped:
                    _knowsFailedStop = false;
                    break;

                case MaintenanceChanged:
                    var begins = pairEvent.Message.Contains("is in maintenance mode.");
                    Check(_knowsMaintenance != begins, "The beginning or the end of the maintenance is already known.");
                    _knowsMaintenance = begins;
                    if (!begins)
                        ForgetProblems(); // Afterwards, everything that is still wrong is reported again.
                    break;
            }
        }

        private void Check(bool isRight, string mistake)
        {
            if (!isRight)
                Mistake ??= mistake;
        }

        private void ForgetProblems() => (KnowsOutage, _knowsFailedRecovery, KnowsFailedFallback, _knowsFailedStop) = (false, false, false, false);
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
        /// Possibly, the server has started the service, or it has changed in another way.
        /// </summary>
        public void RestartServer() => Status = AnyStatus(random);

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

        /// <remarks>A service that hangs is already running, so starting it has no effect. It has to be stopped first.</remarks>
        public Task StartAsync(CancellationToken ct = default)
            => ChangeStatusAsync("Start", Status == HealthStatus.Crashed ? HealthStatus.Crashed : HealthStatus.Running);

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
