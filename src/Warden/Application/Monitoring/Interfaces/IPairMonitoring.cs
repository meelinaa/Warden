using Warden.Application.Configuration;

namespace Warden.Application.Monitoring;

/// <summary>
/// Starts and stops the monitoring of single pairs while Warden is running.
/// </summary>
public interface IPairMonitoring
{
    /// <summary>
    /// Starts to monitor a pair that has just been added. Does nothing if it is already monitored.
    /// </summary>
    void Start(MonitorPairConfig pair);

    /// <summary>
    /// Stops monitoring a pair and waits until this is done. A running switch between its services is completed first.
    /// Afterwards, Warden neither starts nor stops its services any more.
    /// </summary>
    Task StopAsync(string pairName);
}
