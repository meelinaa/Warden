using Warden.Enums;
using Warden.Monitoring.Interfaces;

namespace Warden.Helper;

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
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Service/Container {ContainerName} is running, but HealthCheck URL request failed", containerName);
                return HealthStatus.Crashed;
            }
        }
        return HealthStatus.Running;
    }
}
