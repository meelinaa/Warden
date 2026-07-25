using Docker.DotNet;
using Microsoft.Extensions.Logging;
using System.Net.Http;
using Warden.Models;

namespace Warden.Monitoring;

/// <summary>
/// Factory class for creating instances of IMonitorTarget based on the provided configuration.
/// Allows dynamic instantiation of targets like Windows services, Docker containers, or HTTP pings.
/// </summary>
public interface IMonitorTargetFactory
{
    IMonitorTarget Create(MonitorTargetConfig config);
}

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

        if (config.Type.Contains("windows", StringComparison.OrdinalIgnoreCase))
        {
            return new WindowsServiceMonitor(config.ServiceName, config.HealthCheckUrl, loggerFactory.CreateLogger<WindowsServiceMonitor>(), httpClient);
        }
        if (config.Type.Contains("docker", StringComparison.OrdinalIgnoreCase))
        {
            return new DockerServiceMonitor(dockerClient, config.ContainerName, config.HealthCheckUrl, loggerFactory.CreateLogger<DockerServiceMonitor>(), httpClient);
        }

        if (config.Type.Equals("ping", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(config.HealthCheckUrl)) 
                throw new ArgumentException("HealthCheckUrl is required for Ping monitor.");
            return new HttpPingMonitor(config.HealthCheckUrl, loggerFactory.CreateLogger<HttpPingMonitor>(), httpClient);
        }
        if (config.Type.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return new NoOpMonitor();
        }

        throw new NotSupportedException($"Target type '{config.Type}' is not supported.");
    }
}