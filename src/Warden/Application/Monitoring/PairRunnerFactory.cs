using Microsoft.Extensions.Options;
using Warden.Application.Configuration;
using Warden.Application.Notifications;
using Warden.Application.Storage;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;

namespace Warden.Application.Monitoring;

/// <summary>
/// Creates everything that is needed to monitor a pair, according to its configuration.
/// </summary>
public class PairRunnerFactory(IOptions<MonitorSettings> options, IMonitorTargetFactory targetFactory, PairManager pairManager,
    IEmailNotifier emailNotifier, IMaintenanceMode maintenanceMode, PairHistory history, Checkpoints checkpoints,
    ILogger<PairRunner> logger, TimeProvider timeProvider)
{
    /// <summary>
    /// Creates the runner of a pair, which continues from the last checkpoint. From now on, the API shows the pair.
    /// </summary>
    public PairRunner Create(MonitorPairConfig pair)
    {
        IMonitorTarget main = targetFactory.Create(pair.Main);
        IMonitorTarget fallback = targetFactory.Create(pair.Fallback);
        string targets = $"{pair.Main.ToDefinition().Id}, {pair.Fallback.ToDefinition().Id}";
        PairStateMachine stateMachine = new(pair.Name, main, fallback, pair.ToPolicy(), timeProvider, checkpoints.GetLast(pair.Name), targets);
        PairRunner runner = new(stateMachine, CreateAlerts(pair.Name), TimeSpan.FromSeconds(pair.HealthCheckIntervalSeconds), maintenanceMode,
            history, checkpoints, logger, timeProvider);

        pairManager.Register(pair.Name, stateMachine);
        return runner;
    }

    /// <summary>
    /// Sends the last emails of all pairs that are no longer configured, for example because they were renamed.
    /// </summary>
    public void SendEmailsOfRemovedPairs()
    {
        IEnumerable<string> configuredPairs = options.Value.MonitorPairs.Select(pair => pair.Name);
        foreach (string removedPair in checkpoints.LastPairNames.Except(configuredPairs, StringComparer.OrdinalIgnoreCase))
            CreateAlerts(removedPair).Resend(checkpoints.GetLastUnsentEmails(removedPair));
    }

    private PairAlerts CreateAlerts(string pairName)
        => new(pairName, TimeSpan.FromMinutes(options.Value.AlertCooldownMinutes), emailNotifier, checkpoints, logger, timeProvider);
}
