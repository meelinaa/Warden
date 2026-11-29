using Warden.Domain.Monitoring;

namespace Warden.Infrastructure.Monitoring.Targets;

/// <summary>
/// A monitor that pings a URL via HTTP GET to check its availability.
/// Does not contain logic for starting or stopping local services.
/// </summary>
public class HttpPingMonitor(string healthCheckUrl, ILogger<HttpPingMonitor> logger, HttpClient httpClient) : IMonitorTarget
{
    /// <inheritdoc/>
    public bool IsObserveOnly => true;

    /// <inheritdoc/>
    public async Task<HealthStatus> CheckHealthAsync(CancellationToken ct)
    {
        try
        {
            HttpResponseMessage response = await httpClient.GetAsync(healthCheckUrl, ct);
            if (response.IsSuccessStatusCode)
            {
                return HealthStatus.Running;
            }

            logger.LogWarning("HTTP ping to {Url} failed with status code: {StatusCode}", healthCheckUrl, response.StatusCode);
            return HealthStatus.Crashed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // Warden is stopping. Unlike an HTTP timeout, this says nothing about the target.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "HTTP ping to {Url} failed due to an exception", healthCheckUrl);
            return HealthStatus.Crashed;
        }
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
}
