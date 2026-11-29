using Microsoft.Extensions.Diagnostics.HealthChecks;
using Warden.Application.Notifications;

namespace Warden.Api.HealthChecks;

/// <summary>
/// Shows why no emails can be sent. This does not affect the monitoring, so it is only a warning.
/// </summary>
public class EmailHealthCheck(EmailStatus emailStatus) : IHealthCheck
{
    /// <inheritdoc/>
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        => Task.FromResult(emailStatus.Problem is { } problem
            ? HealthCheckResult.Degraded($"No emails can be sent: {problem}")
            : HealthCheckResult.Healthy());
}
