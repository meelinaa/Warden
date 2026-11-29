using System.ComponentModel;
using System.Runtime.Versioning;
using System.ServiceProcess;
using Warden.Domain.Monitoring;
using Warden.Infrastructure.Monitoring.WindowsServices;

namespace Warden.Infrastructure.Monitoring.Targets;

/// <summary>
/// Monitors a Windows Service's status and optionally its HTTP health check endpoint.
/// Allows the state machine to check health, start, and stop Windows Services.
/// </summary>
[SupportedOSPlatform("windows")]
public class WindowsServiceMonitor(string serviceName, string? healthCheckUrl, ILogger<WindowsServiceMonitor> logger, HttpClient httpClient,
    Func<string, IServiceControllerWrapper>? controllerFactory = null, TimeProvider? timeProvider = null) : IMonitorTarget
{
    /// <summary>
    /// How long a status change, for example starting or stopping, may take.
    /// </summary>
    private static readonly TimeSpan StatusChangeTimeout = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    private readonly string _serviceName = serviceName;
    private readonly string? _healthCheckUrl = healthCheckUrl;
    private readonly ILogger<WindowsServiceMonitor> _logger = logger;
    private readonly HttpClient _httpClient = httpClient;
    private readonly Func<string, IServiceControllerWrapper> _controllerFactory = controllerFactory ?? (name => new ServiceControllerWrapper(name));
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// Dependent services that were running when this service was stopped. Windows has stopped them as well.
    /// </summary>
    private readonly HashSet<string> _stoppedDependents = new(StringComparer.OrdinalIgnoreCase);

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
                case ServiceControllerStatus.PausePending:
                    _logger.LogInformation("Service {ServiceName} is Pausing", _serviceName);
                    return HealthStatus.PausePending;
                case ServiceControllerStatus.ContinuePending:
                    _logger.LogInformation("Service {ServiceName} is Continuing", _serviceName);
                    return HealthStatus.ContinuePending;
                default:
                    _logger.LogWarning("Service {ServiceName} has an unknown status: {Status}", _serviceName, serviceController.Status);
                    return HealthStatus.Crashed;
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
        try
        {
            ServiceControllerStatus status = await WaitForStableStatusAsync(serviceController, ct);
            if (status == ServiceControllerStatus.Running)
            {
                _logger.LogInformation("Service {ServiceName} is already running.", _serviceName);
                return;
            }

            _logger.LogInformation("Attempting to start service {ServiceName}...", _serviceName);
            if (status == ServiceControllerStatus.Paused)
                serviceController.Continue(); // Start would fail, because a paused service still counts as running.
            else
                serviceController.Start();

            // A service that fails while it is starting goes back to Stopped.
            status = await WaitForAsync(serviceController, s => s is ServiceControllerStatus.Running or ServiceControllerStatus.Stopped, ct);
            if (status == ServiceControllerStatus.Stopped)
                throw new InvalidOperationException($"Service '{_serviceName}' stopped again while it was starting.");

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
            ThrowWithReasonIfKnown(ex);
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task StopAsync(CancellationToken ct = default)
    {
        using IServiceControllerWrapper serviceController = _controllerFactory(_serviceName);
        try
        {
            ServiceControllerStatus status = await WaitForStableStatusAsync(serviceController, ct);
            if (status == ServiceControllerStatus.Stopped)
            {
                _logger.LogInformation("Service {ServiceName} is already stopped.", _serviceName);
                return;
            }

            // They are remembered even if the stop fails, because Windows stops them first.
            string[] dependents = serviceController.GetRunningDependents();
            if (dependents.Length > 0)
                _logger.LogWarning("Windows also stops the services that depend on {ServiceName}: {Dependents}", _serviceName, string.Join(", ", dependents));
            _stoppedDependents.UnionWith(dependents);

            _logger.LogInformation("Attempting to stop service {ServiceName}...", _serviceName);
            serviceController.Stop();
            await WaitForAsync(serviceController, s => s == ServiceControllerStatus.Stopped, ct);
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
            ThrowWithReasonIfKnown(ex);
            throw;
        }
    }

    /// <inheritdoc/>
    /// <remarks>A failed start is reported but not repeated later, because the service may have been stopped on purpose by then.</remarks>
    public async Task StartDependentsAsync(CancellationToken ct = default)
    {
        string[] dependents = [.. _stoppedDependents];
        _stoppedDependents.Clear();
        List<string> errors = [];

        foreach (string dependent in dependents)
        {
            try
            {
                WindowsServiceMonitor monitor = new(dependent, null, _logger, _httpClient, _controllerFactory, _timeProvider);
                await monitor.StartAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                errors.Add($"{dependent} ({ex.Message})");
            }
        }

        if (errors.Count > 0)
            throw new InvalidOperationException($"These services depend on '{_serviceName}' and could not be started: {string.Join(", ", errors)}");
    }

    /// <summary>
    /// Adds the reason to errors like "Cannot start service", for example "Access is denied".
    /// ServiceController only names it in the inner exception, so alerts would not show it.
    /// </summary>
    private static void ThrowWithReasonIfKnown(Exception error)
    {
        if (error.InnerException is Win32Exception reason)
            throw new InvalidOperationException($"{error.Message} {reason.Message}", error);
    }

    /// <summary>
    /// Waits until the service is not changing its status, because it accepts no requests during a change.
    /// </summary>
    private Task<ServiceControllerStatus> WaitForStableStatusAsync(IServiceControllerWrapper serviceController, CancellationToken ct)
        => WaitForAsync(serviceController, status => status is ServiceControllerStatus.Running or ServiceControllerStatus.Paused or ServiceControllerStatus.Stopped, ct);

    /// <summary>
    /// Waits until the status of the service meets the condition and returns that status.
    /// </summary>
    /// <exception cref="System.TimeoutException">The status change took too long.</exception>
    private async Task<ServiceControllerStatus> WaitForAsync(IServiceControllerWrapper serviceController, Func<ServiceControllerStatus, bool> condition, CancellationToken ct)
    {
        long startedAt = _timeProvider.GetTimestamp();

        while (true)
        {
            serviceController.Refresh();
            ServiceControllerStatus status = serviceController.Status;
            if (condition(status))
                return status;

            if (_timeProvider.GetElapsedTime(startedAt) >= StatusChangeTimeout)
                throw new System.TimeoutException($"Service '{_serviceName}' still has the status {status} after {StatusChangeTimeout.TotalSeconds} seconds.");

            await Task.Delay(PollInterval, _timeProvider, ct);
        }
    }
}
