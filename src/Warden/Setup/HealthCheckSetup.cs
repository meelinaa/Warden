using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Warden.Api.HealthChecks;

namespace Warden.Setup;

/// <summary>
/// Adds the endpoints that show whether Warden itself works.
/// </summary>
public static class HealthCheckSetup
{
    public static void AddWardenHealthChecks(this WebApplicationBuilder builder)
    {
        builder.Services.AddHealthChecks()
            .AddCheck<MonitoringHealthCheck>("monitoring")
            .AddCheck<EmailHealthCheck>("email");
    }

    public static void MapWardenHealthChecks(this WebApplication app)
    {
        // Live: The process answers. Ready: It also monitors all pairs. Without live and ready: It can also send emails.
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false, ResponseWriter = MonitoringHealthCheck.WriteResponseAsync });
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Name == "monitoring", ResponseWriter = MonitoringHealthCheck.WriteResponseAsync });
        app.MapHealthChecks("/health", new HealthCheckOptions { ResponseWriter = MonitoringHealthCheck.WriteResponseAsync });
    }
}
