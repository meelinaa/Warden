using Docker.DotNet;
using Docker.DotNet.Models;
using Warden.Domain.Monitoring;

namespace Warden.Infrastructure.Monitoring.Targets;

/// <summary>
/// Monitors a Docker container's status and optionally its HTTP health check endpoint.
/// Allows the state machine to check health, start, and stop Docker containers.
/// </summary>
public class DockerServiceMonitor(IDockerClient client, string? containerName, string? healthCheckUrl, ILogger<DockerServiceMonitor> logger, HttpClient httpClient,
    TimeProvider? timeProvider = null) : IMonitorTarget
{
    /// <summary>
    /// How long Docker may take to answer a health check. By default, it would be 100 seconds. If Docker hangs,
    /// this would delay the failover by several minutes.
    /// </summary>
    private static readonly TimeSpan HealthCheckTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long Docker may take to start a container. For a stop, the time that the container itself may need is added.
    /// </summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a container without its own stop timeout may need to stop.
    /// By default, Docker kills a Linux container after 10 seconds and a Windows container after 30 seconds.
    /// </summary>
    private static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(30);

    private readonly string? _containerName = containerName;
    private readonly string? _healthCheckUrl = healthCheckUrl;
    private readonly IDockerClient _client = client;
    private readonly ILogger<DockerServiceMonitor> _logger = logger;
    private readonly HttpClient _httpClient = httpClient;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <inheritdoc/>
    public async Task<HealthStatus> CheckHealthAsync(CancellationToken ct)
    {
        try
        {
            ContainerInspectResponse inspect = await InspectAsync(HealthCheckTimeout, ct);

            switch (inspect.State.Status)
            {
                case "running":
                    return await CheckRunningContainerAsync(inspect.State.Health?.Status, ct);
                case "paused":
                    return HealthStatus.Paused;
                case "created":
                case "exited":
                case "removing": // Docker only reports this once the container is no longer running.
                    return HealthStatus.Stopped;
                case "restarting": // The container has crashed, and Docker waits before it starts it again.
                case "dead": // Docker could not remove the container completely. It cannot be started again.
                default:
                    _logger.LogWarning("Container {ContainerName} has failed (Docker status: {Status})", _containerName, inspect.State.Status);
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

    /// <summary>
    /// Checks a container that is running. If it has its own Docker health check, both that check and the health check URL must succeed.
    /// </summary>
    private async Task<HealthStatus> CheckRunningContainerAsync(string? dockerHealth, CancellationToken ct)
    {
        switch (dockerHealth)
        {
            case "starting": // Docker does not know yet whether the container is healthy.
                return HealthStatus.StartPending;
            case "unhealthy":
                _logger.LogWarning("Container {ContainerName} is running, but its Docker health check fails", _containerName);
                return HealthStatus.Crashed;
            default: // The container is healthy or has no Docker health check.
                return await HealthCheckHelper.CheckUrlHealthAsync(_logger, _containerName, _healthCheckUrl, _httpClient, ct);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Ignores <paramref name="ct"/>, because stopping Warden must not abort a start that has already begun.</remarks>
    public async Task StartAsync(CancellationToken ct)
    {
        try
        {
            _logger.LogInformation("Starting container {ContainerName}", _containerName);
            ContainerInspectResponse inspect = await InspectAsync(RequestTimeout);

            if (inspect.State.Status == "paused") // Docker refuses to start a paused container.
                await SendAsync(token => _client.Containers.UnpauseContainerAsync(_containerName, token), RequestTimeout);
            else
                await SendAsync(token => _client.Containers.StartContainerAsync(_containerName, new ContainerStartParameters(), token), RequestTimeout);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error starting container {ContainerName}", _containerName);
            throw new Exception($"Error starting container {_containerName}: {ex.Message}", ex);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Ignores <paramref name="ct"/>, because stopping Warden must not abort a stop that has already begun.</remarks>
    public async Task StopAsync(CancellationToken ct)
    {
        try
        {
            _logger.LogInformation("Stopping container {ContainerName}", _containerName);
            ContainerInspectResponse inspect = await InspectAsync(RequestTimeout);

            // Docker gives the container this time before it kills it. Warden does not change it,
            // because a database, for example, may need more time to write its data. A negative value means no limit.
            TimeSpan stopTimeout = inspect.Config?.StopTimeout is { } timeout && timeout >= TimeSpan.Zero ? timeout : DefaultStopTimeout;
            await SendAsync(token => _client.Containers.StopContainerAsync(_containerName, new ContainerStopParameters(), token), stopTimeout + RequestTimeout);
        }
        catch (DockerContainerNotFoundException)
        {
            _logger.LogWarning("Container {ContainerName} does not exist, so there is nothing to stop", _containerName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error stopping container {ContainerName}", _containerName);
            throw new Exception($"Error stopping container {_containerName}: {ex.Message}", ex);
        }
    }

    private Task<ContainerInspectResponse> InspectAsync(TimeSpan timeLimit, CancellationToken ct = default)
        => SendAsync(token => _client.Containers.InspectContainerAsync(_containerName, token), timeLimit, ct);

    private Task SendAsync(Func<CancellationToken, Task> request, TimeSpan timeLimit)
        => SendAsync(async token => { await request(token); return true; }, timeLimit);

    /// <summary>
    /// Sends a request to Docker and waits for the answer.
    /// </summary>
    /// <param name="ct">Stops waiting when Warden is stopping. Only health checks may be aborted like this.</param>
    /// <exception cref="TimeoutException">Docker did not answer within the time limit.</exception>
    private async Task<T> SendAsync<T>(Func<CancellationToken, Task<T>> request, TimeSpan timeLimit, CancellationToken ct = default)
    {
        using CancellationTokenSource timeoutCts = new(timeLimit, _timeProvider);
        using CancellationTokenSource requestCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, ct);
        try
        {
            return await request(requestCts.Token);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"There was no answer from Docker within {timeLimit.TotalSeconds} seconds.");
        }
    }
}
