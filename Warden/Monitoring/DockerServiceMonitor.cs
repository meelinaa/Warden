using Docker.DotNet;
using Docker.DotNet.Models;
using Warden.Enums;

namespace Warden.Monitoring
{
    /// <summary>
    /// Monitors a Docker container's status and optionally its HTTP health check endpoint.
    /// Allows the state machine to check health, start, and stop Docker containers.
    /// </summary>
    public class DockerServiceMonitor(DockerClient client, string? containerName, string? healthCheckUrl, ILogger<DockerServiceMonitor> logger, HttpClient httpClient) : IMonitorTarget
    {
        private readonly string? _containerName = containerName;
        private readonly string? _healthCheckUrl = healthCheckUrl;
        private readonly DockerClient _client = client;
        private readonly ILogger<DockerServiceMonitor> _logger = logger;
        private readonly HttpClient _httpClient = httpClient;

        /// <inheritdoc/>
        public async Task<HealthStatus> CheckHealthAsync(CancellationToken ct)
        {
            ContainerInspectResponse inspect = await _client.Containers.InspectContainerAsync(_containerName, ct);
            try
            {

                switch (inspect.State.Status)
                {
                    case "running":
                        return await CheckUrlHealthAsync(ct);
                    case "paused":
                        return HealthStatus.Paused;
                    case "exited":
                        return HealthStatus.Stopped;
                    default:
                        _logger.LogWarning("Container {ContainerName} is in an unexpected state: {Status}", _containerName, inspect.State.Status);
                        return HealthStatus.Crashed;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Error checking health of container {_containerName}");
                throw new Exception($"Error checking health of container {_containerName}: {ex.Message}", ex);
            }
        }

        private async Task<HealthStatus> CheckUrlHealthAsync(CancellationToken ct)
        {
            if (!string.IsNullOrWhiteSpace(_healthCheckUrl))
            {
                try
                {
                    HttpResponseMessage response = await _httpClient.GetAsync(_healthCheckUrl, ct);
                    if (!response.IsSuccessStatusCode)
                    {
                        _logger.LogWarning("Container {ContainerName} is running, but HealthCheck URL returned {StatusCode}", _containerName, response.StatusCode);
                        return HealthStatus.Crashed;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Container {ContainerName} is running, but HealthCheck URL request failed", _containerName);
                    return HealthStatus.Crashed;
                }
            }
            return HealthStatus.Running;
        }

        /// <inheritdoc/>
        public Task StartAsync(CancellationToken ct)
        {
            try
            {
                _logger.LogInformation($"Starting container {_containerName}");
                client.Containers.StartContainerAsync(_containerName, new ContainerStartParameters(), ct);
                return Task.CompletedTask;
            }
            catch
            {
                _logger.LogError($"Error starting container {_containerName}");
                throw new Exception($"Error starting container {_containerName}");
            }
        }

        /// <inheritdoc/>
        public Task StopAsync(CancellationToken ct)
        {
            try
            {
                _logger.LogInformation($"Stopping container {_containerName}");
                client.Containers.StopContainerAsync(_containerName, new ContainerStopParameters(), ct);
                return Task.CompletedTask;
            }
            catch
            {
                _logger.LogError($"Error stopping container {_containerName}");
                throw new Exception($"Error stopping container {_containerName}");
            }
        }
    }
}
