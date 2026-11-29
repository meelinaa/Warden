using Docker.DotNet;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;
using Warden.Domain.Monitoring;
using Warden.Infrastructure.Monitoring.Targets;

namespace Warden.Infrastructure.Monitoring;

/// <summary>
/// Factory class for creating instances of IMonitorTarget based on the provided configuration.
/// Allows dynamic instantiation of targets like Windows services, Docker containers, or HTTP pings.
/// </summary>
public class MonitorTargetFactory(ILoggerFactory loggerFactory, IDockerClient dockerClient, IHttpClientFactory httpClientFactory) : IMonitorTargetFactory
{
    /// <summary>
    /// Creates an IMonitorTarget instance depending on the configuration type.
    /// </summary>
    public IMonitorTarget Create(MonitorTargetConfig config)
    {
        HttpClient httpClient = httpClientFactory.CreateClient();

        switch (config.GetTargetType())
        {
            case MonitorTargetType.WindowsService:
                if (!OperatingSystem.IsWindows())
                    throw new PlatformNotSupportedException("The type WindowsService is only available on Windows.");
                return new WindowsServiceMonitor(config.ServiceName, config.HealthCheckUrl, loggerFactory.CreateLogger<WindowsServiceMonitor>(), httpClient);

            case MonitorTargetType.Docker:
                return new DockerServiceMonitor(dockerClient, config.ContainerName, config.HealthCheckUrl, loggerFactory.CreateLogger<DockerServiceMonitor>(), httpClient);

            case MonitorTargetType.Ping:
                if (string.IsNullOrWhiteSpace(config.HealthCheckUrl))
                    throw new ArgumentException("HealthCheckUrl is required for Ping monitor.");
                return new HttpPingMonitor(config.HealthCheckUrl, loggerFactory.CreateLogger<HttpPingMonitor>(), httpClient);

            case MonitorTargetType.None:
                return new NoOpMonitor();

            default:
                throw new NotSupportedException($"Target type '{config.Type}' is not supported.");
        }
    }
}