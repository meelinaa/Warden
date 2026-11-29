using Warden.Domain.Monitoring;

namespace Warden.Infrastructure.Monitoring;

public class HealthCheckHelper()
{
    public static async Task<HealthStatus> CheckUrlHealthAsync(ILogger<IMonitorTarget> logger, string? containerName, string? healthCheckUrl, HttpClient httpClient, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(healthCheckUrl))
        {
            try
            {
                HttpResponseMessage response = await httpClient.GetAsync(healthCheckUrl, ct);
                if (!response.IsSuccessStatusCode)
                {
                    logger.LogWarning("Service/Container {ContainerName} is running, but HealthCheck URL returned {StatusCode}", containerName, response.StatusCode);
                    return HealthStatus.Crashed;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // Warden is stopping. Unlike an HTTP timeout, this says nothing about the target.
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Service/Container {ContainerName} is running, but HealthCheck URL request failed", containerName);
                return HealthStatus.Crashed;
            }
        }
        return HealthStatus.Running;
    }
}
