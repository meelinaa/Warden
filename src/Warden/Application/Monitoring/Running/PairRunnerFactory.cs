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
    IEmailNotifier emailNotifier, IMaintenanceMode maintenanceMode, PairHistory history, Checkpoints checkpoints, StatusFeed feed,
    ILogger<PairRunner> logger, TimeProvider timeProvider)
{
    private readonly Lock _lock = new();

    /// <summary>
    /// The alerts of all pairs that were ever monitored. If a pair is removed and added again, its emails may still be sent in the background.
    /// Its new runner therefore uses the same alerts. Otherwise, both would save their own unsent emails for the same pair.
    /// </summary>
    private readonly Dictionary<string, PairAlerts> _alerts = [with(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Creates the runner of a pair, which continues from the last checkpoint. From now on, the API shows the pair.
    /// </summary>
    /// <param name="startReason">Why there is a gap in the history, if the pair was monitored before.</param>
    /// <param name="getSettings">Returns the current settings of the pair, because its emails can be changed while it is monitored.
    /// Without it, the settings stay as they are.</param>
    public PairRunner Create(MonitorPairConfig pair, string startReason = "Warden has been restarted.", Func<MonitorPairConfig>? getSettings = null)
    {
        IMonitorTarget main = targetFactory.Create(pair.Main);
        IMonitorTarget fallback = targetFactory.Create(pair.Fallback);
        string targets = $"{pair.Main.ToDefinition().Id}, {pair.Fallback.ToDefinition().Id}";
        PairStateMachine stateMachine = new(pair.Name, main, fallback, pair.ToPolicy(), timeProvider, checkpoints.GetLast(pair.Name), targets);
        PairAlerts alerts = GetAlerts(pair.Name);
        alerts.BeginAgain(); // A pair that was removed and is added again begins from the start. Otherwise, a new outage could wait for the cooldown.
        alerts.GetSettings = getSettings ?? (() => pair);
        PairRunner runner = new(stateMachine, alerts, TimeSpan.FromSeconds(pair.HealthCheckIntervalSeconds), maintenanceMode,
            history, checkpoints, feed, startReason, logger, timeProvider);

        pairManager.Register(pair.Name, stateMachine);
        return runner;
    }

    /// <summary>
    /// Sends the last emails of all pairs that are no longer configured, for example because they were renamed.
    /// If such a pair is added again later, it begins from the start.
    /// </summary>
    public void SendEmailsOfRemovedPairs(IEnumerable<string> configuredPairs)
    {
        foreach (string removedPair in checkpoints.LastPairNames.Except(configuredPairs, StringComparer.OrdinalIgnoreCase))
        {
            GetAlerts(removedPair).Resend(checkpoints.GetLastUnsentEmails(removedPair));
            checkpoints.Forget(removedPair);
        }
    }

    private PairAlerts GetAlerts(string pairName)
    {
        lock (_lock)
        {
            if (!_alerts.TryGetValue(pairName, out PairAlerts? alerts))
                _alerts[pairName] = alerts = new PairAlerts(pairName, TimeSpan.FromMinutes(options.Value.AlertCooldownMinutes), emailNotifier, checkpoints, logger, timeProvider);

            return alerts;
        }
    }
}
