using Warden.Application.Configuration;
using Warden.Domain.Monitoring;

namespace Warden.Application.Monitoring;


/// <summary>
/// Factory class for creating instances of IMonitorTarget based on the provided configuration.
/// Allows dynamic instantiation of targets like Windows services, Docker containers, or HTTP pings.
/// </summary>
public interface IMonitorTargetFactory
{
    IMonitorTarget Create(MonitorTargetConfig config);
}
