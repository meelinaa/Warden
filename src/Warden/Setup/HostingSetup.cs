using Warden.Application.Monitoring;
using Warden.Application.Notifications;
using Warden.Application.Storage;
using Warden.Infrastructure.Storage;

namespace Warden.Setup;

/// <summary>
/// Sets up how Warden runs: as a Windows service, with its background services and the time to stop them.
/// </summary>
public static class HostingSetup
{
    public static void AddHosting(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton(TimeProvider.System);

        // Run as a Windows Service
        builder.Services.AddWindowsService(options =>
        {
            options.ServiceName = "Warden Monitor";
        });

        // When Warden is stopped, a running switch between the services must be completed. Otherwise, possibly none of them is running.
        // Windows services can need up to 3 minutes for it, with up to 1 minute for each step. A failover stops the main service,
        // stops an unhealthy fallback and starts it again. A recovery stops the main service, starts it and then has to stop it again.
        // After that, Warden needs up to 30 seconds to send its emails. Normally, it stops at once.
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromMinutes(4));

        // The host starts these services in this order and stops them in the reverse order. The worker therefore finds everything
        // that was saved before the restart, and its last changes are still saved when Warden is stopped.
        // So they stay together here, although they belong to different topics.
        builder.Services.AddHostedService(services => services.GetRequiredService<DataFolderCheck>());
        builder.Services.AddHostedService<StorageWriter>();
        builder.Services.AddHostedService<PairCatalogLoader>();
        builder.Services.AddHostedService<Worker>();
        builder.Services.AddHostedService<EmailCheck>();
    }
}
