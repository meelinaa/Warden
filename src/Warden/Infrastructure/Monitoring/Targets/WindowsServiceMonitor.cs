using System.ServiceProcess;
using Warden.Domain.Monitoring;
using Warden.Infrastructure.Monitoring.WindowsServices;

namespace Warden.Infrastructure.Monitoring.Targets;

/// <summary>
/// Monitors a Windows Service's status and optionally its HTTP health check endpoint.
/// Allows the state machine to check health, start, and stop Windows Services.
/// </summary>
public class WindowsServiceMonitor(string serviceName, string? healthCheckUrl, ILogger<WindowsServiceMonitor> logger, HttpClient httpClient,
    Func<string, IServiceControllerWrapper>? controllerFactory = null, TimeProvider? timeProvider = null) : IMonitorTarget
{
    /// <summary>
    /// How long starting or stopping a service may take.
    /// </summary>
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    private readonly string _serviceName = serviceName;
    private readonly string? _healthCheckUrl = healthCheckUrl;
    private readonly ILogger<WindowsServiceMonitor> _logger = logger;
    private readonly HttpClient _httpClient = httpClient;
    private readonly Func<string, IServiceControllerWrapper> _controllerFactory = controllerFactory ?? (name => new ServiceControllerWrapper(name));
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// Checks the health of the Windows Service and its health check URL if configured.
    /// </summary>
    public async Task<HealthStatus> CheckHealthAsync(CancellationToken ct)
    {
        using IServiceControllerWrapper serviceController = _controllerFactory(_serviceName);
        try
        {
            switch (serviceController.Status)
            {
                case ServiceControllerStatus.Running:
                    return await HealthCheckHelper.CheckUrlHealthAsync(_logger, _serviceName, _healthCheckUrl, _httpClient, ct);
                case ServiceControllerStatus.Stopped:
                    _logger.LogWarning("Service {ServiceName} is Stopped", _serviceName);
                    return HealthStatus.Stopped;
                case ServiceControllerStatus.Paused:
                    _logger.LogInformation("Service {ServiceName} is Paused", _serviceName);
                    return HealthStatus.Paused;
                case ServiceControllerStatus.StartPending:
                    _logger.LogInformation("Service {ServiceName} is Starting", _serviceName);
                    return HealthStatus.StartPending;
                case ServiceControllerStatus.StopPending:
                    _logger.LogInformation("Service {ServiceName} is Stopping", _serviceName);
                    return HealthStatus.StopPending;
                default:
                    _logger.LogInformation("Service {ServiceName} status is Changing", _serviceName);
                    return HealthStatus.ContinuePending;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // Warden is stopping, this says nothing about the service.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while checking health for {ServiceName}", _serviceName);
            return HealthStatus.Crashed;
        }
    }

    /// <inheritdoc/>
    public async Task StartAsync(CancellationToken ct = default)
    {
        using IServiceControllerWrapper serviceController = _controllerFactory(_serviceName);
        long startedAt = _timeProvider.GetTimestamp();
        try
        {
            if (serviceController.Status == ServiceControllerStatus.Running)
            {
                _logger.LogInformation("Service {ServiceName} is already running.", _serviceName);
                return;
            }
            if (serviceController.Status == ServiceControllerStatus.StartPending)
            {
                _logger.LogInformation("Service {ServiceName} is already starting.", _serviceName);
                return;
            }

            _logger.LogInformation("Attempting to start service {ServiceName}...", _serviceName);
            serviceController.Start();
            await WaitForAsync(serviceController, status => status == ServiceControllerStatus.Running, startedAt, ct);
            _logger.LogInformation("Service {ServiceName} started successfully.", _serviceName);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogWarning("Operation was canceled while waiting for the service {ServiceName} to start.", _serviceName);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while starting the service {ServiceName}.", _serviceName);
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task StopAsync(CancellationToken ct = default)
    {
        using IServiceControllerWrapper serviceController = _controllerFactory(_serviceName);
        long startedAt = _timeProvider.GetTimestamp();
        try
        {
            if (serviceController.Status == ServiceControllerStatus.Stopped)
            {
                _logger.LogInformation("Service {ServiceName} is already stopped.", _serviceName);
                return;
            }
            if (serviceController.Status == ServiceControllerStatus.StopPending)
            {
                _logger.LogInformation("Service {ServiceName} is already stopping.", _serviceName);
                return;
            }
            if (serviceController.Status == ServiceControllerStatus.Paused)
            {
                _logger.LogWarning("Service {ServiceName} is paused. Cannot stop a paused service.", _serviceName);
                return;
            }
            if (serviceController.Status == ServiceControllerStatus.PausePending)
            {
                _logger.LogWarning("Service {ServiceName} is pausing. Cannot stop a service that is pausing.", _serviceName);
                return;
            }
            if (serviceController.Status == ServiceControllerStatus.StartPending)
            {
                _logger.LogWarning("Service {ServiceName} is starting. Cannot stop a service that is starting.", _serviceName);
                return;
            }
            if (serviceController.Status == ServiceControllerStatus.ContinuePending)
            {
                _logger.LogWarning("Service {ServiceName} is continuing. Cannot stop a service that is continuing.", _serviceName);
                return;
            }

            _logger.LogInformation("Attempting to stop service {ServiceName}...", _serviceName);
            serviceController.Stop();
            await WaitForAsync(serviceController, status => status == ServiceControllerStatus.Stopped, startedAt, ct);
            _logger.LogInformation("Service {ServiceName} stopped successfully.", _serviceName);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogWarning("Operation was canceled while waiting for the service {ServiceName} to stop.", _serviceName);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while stopping the service {ServiceName}.", _serviceName);
            throw;
        }
    }

    /// <summary>
    /// Waits until the status of the service meets the condition and returns that status.
    /// </summary>
    /// <param name="startedAt">Start of the whole operation. The time limit applies from this point.</param>
    /// <exception cref="System.TimeoutException">The time limit was reached.</exception>
    private async Task<ServiceControllerStatus> WaitForAsync(IServiceControllerWrapper serviceController, Func<ServiceControllerStatus, bool> condition, long startedAt, CancellationToken ct)
    {
        while (true)
        {
            serviceController.Refresh();
            ServiceControllerStatus status = serviceController.Status;
            if (condition(status))
                return status;

            if (_timeProvider.GetElapsedTime(startedAt) >= OperationTimeout)
                throw new System.TimeoutException($"Service '{_serviceName}' still has the status {status} after {OperationTimeout.TotalSeconds} seconds.");

            await Task.Delay(PollInterval, _timeProvider, ct);
        }
    }
}
