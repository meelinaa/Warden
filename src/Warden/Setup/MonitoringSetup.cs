using Docker.DotNet;
using Warden.Application.Monitoring;
using Warden.Infrastructure.Maintenance;
using Warden.Infrastructure.Monitoring;

namespace Warden.Setup;

/// <summary>
/// Adds everything that checks the pairs and switches between their services.
/// </summary>
public static class MonitoringSetup
{
    public static void AddMonitoring(this WebApplicationBuilder builder)
    {
        // Uses the local Docker: a named pipe on Windows and a Unix socket on Linux.
        builder.Services.AddSingleton<IDockerClient>(_ => new DockerClientConfiguration().CreateClient());

        // For health checks. They have their own time limit.
        builder.Services.AddHttpClient();

        builder.Services.AddSingleton<IMonitorTargetFactory, MonitorTargetFactory>();
        builder.Services.AddSingleton<PairManager>();
        builder.Services.AddSingleton<PairRunnerFactory>();
        builder.Services.AddSingleton<StatusFeed>();
        builder.Services.AddSingleton<PairSupervisor>();
        builder.Services.AddSingleton<IPairMonitoring>(services => services.GetRequiredService<PairSupervisor>());
        builder.Services.AddSingleton<PairCatalog>();
        builder.Services.AddSingleton<IMaintenanceMode>(services => ActivatorUtilities.CreateInstance<MaintenanceFile>(services,
            Path.Combine(AppContext.BaseDirectory, "maintenance.txt"),
            (Func<IEnumerable<string>>)(() => services.GetRequiredService<PairCatalog>().Pairs.Select(pair => pair.Name))));
    }
}
