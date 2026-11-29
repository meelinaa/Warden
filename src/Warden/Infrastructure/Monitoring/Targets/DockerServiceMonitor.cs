using Docker.DotNet;
using Docker.DotNet.Models;
using Warden.Domain.Monitoring;

namespace Warden.Infrastructure.Monitoring.Targets;

/// <summary>
/// Monitors a Docker container's status and optionally its HTTP health check endpoint.
/// Allows the state machine to check health, start, and stop Docker containers.
/// </summary>
public class DockerServiceMonitor(IDockerClient client, string? containerName, string? healthCheckUrl, ILogger<DockerServiceMonitor> logger, HttpClient httpClient) : IMonitorTarget
{
    private readonly string? _containerName = containerName;
    private readonly string? _healthCheckUrl = healthCheckUrl;
    private readonly IDockerClient _client = client;
    private readonly ILogger<DockerServiceMonitor> _logger = logger;
    private readonly HttpClient _httpClient = httpClient;

    /// <inheritdoc/>
    public async Task<HealthStatus> CheckHealthAsync(CancellationToken ct)
    {
        try
        {
            ContainerInspectResponse inspect = await _client.Containers.InspectContainerAsync(_containerName, ct);

            switch (inspect.State.Status)
            {
                case "running":
                    return await HealthCheckHelper.CheckUrlHealthAsync(_logger, _containerName, _healthCheckUrl, _httpClient, ct);
                case "paused":
                    return HealthStatus.Paused;
                case "exited":
                    return HealthStatus.Stopped;
                default:
                    _logger.LogWarning("Container {ContainerName} is in an unexpected state: {Status}", _containerName, inspect.State.Status);
                    return HealthStatus.Crashed;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // Warden is stopping, this says nothing about the container.
        }
        catch (Exception ex)
        {
            // For example, the container does not exist or Docker cannot be reached.
            _logger.LogError(ex, "Error checking health of container {ContainerName}", _containerName);
            return HealthStatus.Crashed;
        }
    }       

    /// <inheritdoc/>
    public async Task StartAsync(CancellationToken ct)
    {
        try
        {
            _logger.LogInformation("Starting container {ContainerName}", _containerName);
            using CancellationTokenSource timeoutCts = new(TimeSpan.FromSeconds(10)); // 10s timeout for starting the container
            // Intentionally not using ct here: a Warden shutdown must not abort a container start mid-operation.
            ContainerInspectResponse inspect = await _client.Containers.InspectContainerAsync(_containerName, timeoutCts.Token);

            if (inspect.State.Status == "paused")
                await _client.Containers.UnpauseContainerAsync(_containerName, timeoutCts.Token); // Docker refuses to start a paused container.
            else
                await _client.Containers.StartContainerAsync(_containerName, new ContainerStartParameters(), timeoutCts.Token);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error starting container {ContainerName}", _containerName);
            throw new Exception($"Error starting container {_containerName}: {ex.Message}", ex);
        }
    }

    /// <inheritdoc/>
    public async Task StopAsync(CancellationToken ct)
    {
        try
        {
            _logger.LogInformation("Stopping container {ContainerName}", _containerName);
            using CancellationTokenSource timeoutCts = new(TimeSpan.FromSeconds(10)); // 10s timeout for stopping the container
            await _client.Containers.StopContainerAsync(_containerName, new ContainerStopParameters(), timeoutCts.Token); // Intentionally not using ct here: a Warden shutdown must not abort a container stop mid-operation.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error stopping container {ContainerName}", _containerName);
            throw new Exception($"Error stopping container {_containerName}: {ex.Message}", ex);
        }
    }
}
