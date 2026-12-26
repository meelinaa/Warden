using Docker.DotNet;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;
using Warden.Domain.Monitoring;
using Warden.Infrastructure.Monitoring.Targets;
using Warden.Infrastructure.Monitoring.WindowsServices;

namespace Warden.Infrastructure.Monitoring;

/// <summary>
/// Factory class for creating instances of IMonitorTarget based on the provided configuration.
/// Allows dynamic instantiation of targets like Windows services, Docker containers, or HTTP pings.
/// </summary>
/// <param name="controllerFactory">Only for tests, so that they do not need real Windows services.</param>
public class MonitorTargetFactory(ILoggerFactory loggerFactory, IDockerClient dockerClient, IHttpClientFactory httpClientFactory,
    TimeProvider timeProvider, Func<string, IServiceControllerWrapper>? controllerFactory = null) : IMonitorTargetFactory
{
    /// <summary>
    /// Creates an IMonitorTarget instance depending on the configuration type.
    /// </summary>
    public IMonitorTarget Create(MonitorTargetConfig config)
    {
        HttpClient httpClient = httpClientFactory.CreateClient();

        return config.ToDefinition() switch
        {
            WindowsServiceTarget service when OperatingSystem.IsWindows() => new WindowsServiceMonitor(service.ServiceName, service.HealthCheckUrl,
                loggerFactory.CreateLogger<WindowsServiceMonitor>(), httpClient, controllerFactory, timeProvider),
            WindowsServiceTarget => throw new PlatformNotSupportedException("The type WindowsService is only available on Windows."),
            DockerTarget docker => new DockerServiceMonitor(dockerClient, docker.ContainerName, docker.HealthCheckUrl,
                loggerFactory.CreateLogger<DockerServiceMonitor>(), httpClient, timeProvider),
            PingTarget ping => new HttpPingMonitor(ping.HealthCheckUrl, loggerFactory.CreateLogger<HttpPingMonitor>(), httpClient, timeProvider),
            NoTarget => new NoOpMonitor()
        };
    }
}
