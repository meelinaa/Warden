using Warden.Domain.Monitoring;

namespace Warden.Infrastructure.Monitoring.Targets;

/// <summary>
/// A monitor that pings a URL via HTTP GET to check its availability.
/// Does not contain logic for starting or stopping local services.
/// </summary>
public class HttpPingMonitor(string healthCheckUrl, ILogger<HttpPingMonitor> logger, HttpClient httpClient, TimeProvider? timeProvider = null) : IMonitorTarget
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly TargetLog _log = new(logger, RemoveSecrets(healthCheckUrl), timeProvider ?? TimeProvider.System);

    /// <inheritdoc/>
    public bool IsObserveOnly => true;

    /// <inheritdoc/>
    public async Task<HealthStatus> CheckHealthAsync(CancellationToken ct)
    {
        CheckReport report = await HealthCheckHelper.CheckUrlHealthAsync(healthCheckUrl, httpClient, _timeProvider, ct);
        _log.WriteCheck(report);
        return report.Status;
    }

    /// <summary>
    /// For an external URL ping, a service cannot be started. The call is ignored.
    /// </summary>
    public Task StartAsync(CancellationToken ct = default)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// For an external URL ping, a service cannot be stopped. The call is ignored.
    /// </summary>
    public Task StopAsync(CancellationToken ct = default)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// Removes everything from the URL that may be secret and must not be logged: a user name, a password and parameters.
    /// </summary>
    private static string RemoveSecrets(string url)
        => new Uri(url).GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
}
