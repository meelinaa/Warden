using Microsoft.Extensions.Options;
using Warden.Application.Configuration;
using Warden.Application.Notifications;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;

namespace Warden.Application.Monitoring;

/// <summary>
/// Creates everything that is needed to monitor a pair, according to its configuration.
/// </summary>
public class PairRunnerFactory(IOptions<MonitorSettings> options, IMonitorTargetFactory targetFactory, PairManager pairManager,
    IEmailNotifier emailNotifier, IMaintenanceMode maintenanceMode, ILogger<PairRunner> logger, TimeProvider timeProvider)
{
    /// <summary>
    /// Creates the runner of a pair. From now on, the API shows the pair.
    /// </summary>
    public PairRunner Create(MonitorPairConfig pair)
    {
        IMonitorTarget main = targetFactory.Create(pair.Main);
        IMonitorTarget fallback = targetFactory.Create(pair.Fallback);
        PairStateMachine stateMachine = new(pair.Name, main, fallback, pair.ToPolicy(), timeProvider);
        PairAlerts alerts = new(pair.Name, TimeSpan.FromMinutes(options.Value.AlertCooldownMinutes), emailNotifier, logger, timeProvider);
        PairRunner runner = new(stateMachine, alerts, TimeSpan.FromSeconds(pair.HealthCheckIntervalSeconds), maintenanceMode, logger, timeProvider);

        pairManager.Register(pair.Name, stateMachine);
        return runner;
    }
}
