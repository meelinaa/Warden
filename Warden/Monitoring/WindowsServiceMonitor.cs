using System.ServiceProcess;
using Warden.Enums;
using Warden.Helper;
using Warden.Models;

namespace Warden.Monitoring
{
    /// <summary>
    /// Monitors a Windows Service's status and optionally its HTTP health check endpoint.
    /// Allows the state machine to check health, start, and stop Windows Services.
    /// </summary>
    public class WindowsServiceMonitor(string serviceName, string? healthCheckUrl, ILogger<WindowsServiceMonitor> logger, HttpClient httpClient, Func<string, IServiceControllerWrapper>? controllerFactory = null) : IMonitorTarget
    {
        private readonly string _serviceName = serviceName;
        private readonly string? _healthCheckUrl = healthCheckUrl;
        private readonly ILogger<WindowsServiceMonitor> _logger = logger;
        private readonly HttpClient _httpClient = httpClient;
        private readonly Func<string, IServiceControllerWrapper> _controllerFactory = controllerFactory ?? (name => new ServiceControllerWrapper(name));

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

                TimeSpan timeout = TimeSpan.FromSeconds(30);
                using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(timeout);

                while (!cts.IsCancellationRequested)
                {
                    serviceController.Refresh();
                    if (serviceController.Status == ServiceControllerStatus.Running)
                    {
                        _logger.LogInformation("Service {ServiceName} started successfully.", _serviceName);
                        return;
                    }
                    await Task.Delay(500, cts.Token);
                }

                _logger.LogWarning("Timeout reached while waiting for the service {ServiceName} to start.", _serviceName);
            }
            catch (OperationCanceledException)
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

                TimeSpan timeout = TimeSpan.FromSeconds(30);
                using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(timeout);

                while (!cts.IsCancellationRequested)
                {
                    serviceController.Refresh();
                    if (serviceController.Status == ServiceControllerStatus.Stopped)
                    {
                        _logger.LogInformation("Service {ServiceName} stopped successfully.", _serviceName);
                        return;
                    }
                    await Task.Delay(500, cts.Token);
                }

                _logger.LogWarning("Timeout reached while waiting for the service {ServiceName} to stop.", _serviceName);
            }
            catch (OperationCanceledException)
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
    }
}
