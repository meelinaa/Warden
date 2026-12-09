using Docker.DotNet;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using Scalar.AspNetCore;
using Warden.Api.Dashboard;
using Warden.Api.HealthChecks;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;
using Warden.Application.Notifications;
using Warden.Application.Storage;
using Warden.Infrastructure.CommandLine;
using Warden.Infrastructure.Logging;
using Warden.Infrastructure.Maintenance;
using Warden.Infrastructure.Monitoring;
using Warden.Infrastructure.Notifications;
using Warden.Infrastructure.Storage;

// "Warden.exe hash-password" creates the hash of the dashboard password instead of starting Warden.
if (args is [PasswordCommand.Name])
    return PasswordCommand.RunInConsole();

// The settings are next to the app, unless another folder is set. By default, .NET would use the current folder.
WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = SettingsFolder.Find(args)
});
builder.AddWardenLogging();

// Uses the local Docker: a named pipe on Windows and a Unix socket on Linux.
builder.Services.AddSingleton<IDockerClient>(_ => new DockerClientConfiguration().CreateClient());

// Warden does not start with a wrong configuration. Without ErrorOnUnknownConfiguration, a typo in the name of a setting
// would have no effect, and a value that cannot be read would even remove the whole pair without a message.
MonitorSettingsValidator validator = new(OperatingSystem.IsWindows());
builder.Services.AddSingleton(validator); // Also checks pairs that are added in the dashboard
builder.Services.AddSingleton<IValidateOptions<MonitorSettings>>(validator);
builder.Services.AddOptions<MonitorSettings>()
    .Bind(builder.Configuration.GetSection("MonitorSettings"), options => options.ErrorOnUnknownConfiguration = true)
    .ValidateOnStart();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IMonitorTargetFactory, MonitorTargetFactory>();
builder.Services.AddSingleton<PairManager>();
builder.Services.AddSingleton<PairRunnerFactory>();
builder.Services.AddSingleton<SmtpEmailNotifier>();
builder.Services.AddSingleton(services => new EmailStatus(services.GetRequiredService<SmtpEmailNotifier>()));
builder.Services.AddSingleton<IEmailNotifier>(services => services.GetRequiredService<EmailStatus>());
builder.Services.AddSingleton<IMaintenanceMode>(services => ActivatorUtilities.CreateInstance<MaintenanceFile>(services,
    Path.Combine(AppContext.BaseDirectory, "maintenance.txt"),
    (Func<IEnumerable<string>>)(() => services.GetRequiredService<PairCatalog>().Pairs.Select(pair => pair.Name))));

// The pairs, the history and the state for a restart are saved next to the app.
string dataFolder = Path.Combine(AppContext.BaseDirectory, "data");
builder.Services.AddSingleton<IPairStore>(new PairFile(Path.Combine(dataFolder, "pairs.json")));
builder.Services.AddSingleton<StatusFeed>();
builder.Services.AddSingleton<PairSupervisor>();
builder.Services.AddSingleton<IPairMonitoring>(services => services.GetRequiredService<PairSupervisor>());
builder.Services.AddSingleton<PairCatalog>();
builder.Services.AddSingleton<IHistoryStore>(services =>
    ActivatorUtilities.CreateInstance<HistoryFile>(services, Path.Combine(dataFolder, "history.jsonl")));
builder.Services.AddSingleton<ICheckpointStore>(services =>
    ActivatorUtilities.CreateInstance<CheckpointFile>(services, Path.Combine(dataFolder, "checkpoint.json")));
builder.Services.AddSingleton<PairHistory>();
builder.Services.AddSingleton<Checkpoints>();

// For health checks. They have their own time limit.
builder.Services.AddHttpClient();

// Run as a Windows Service
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "Warden Monitor";
});

// When Warden is stopped, a running switch between the services must be completed. Otherwise, possibly none of them is running.
// Windows services can need up to 3 minutes for it, with up to 1 minute for each step. A failover stops the main service,
// stops an unhealthy fallback and starts it again. A recovery stops the main service, starts it and then has to stop it again. After that, Warden needs up to 30 seconds to send its emails. Normally, it stops at once.
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromMinutes(4));

// The host starts these services in this order and stops them in the reverse order. The worker therefore finds everything
// that was saved before the restart, and its last changes are still saved when Warden is stopped.
builder.Services.AddHostedService<StorageWriter>();
builder.Services.AddHostedService<PairCatalogLoader>();
builder.Services.AddHostedService<Worker>();
builder.Services.AddHostedService<EmailCheck>();
builder.Services.AddControllers();
builder.AddDashboard();
builder.Services.AddHealthChecks()
    .AddCheck<MonitoringHealthCheck>("monitoring")
    .AddCheck<EmailHealthCheck>("email");

// Register OpenAPI – the native .NET solution for typed schema generation from controller attributes and DTOs.
builder.Services.AddOpenApi("v1", options =>
{
    options.AddDocumentTransformer((document, context, ct) =>
    {
        document.Info.Title = "Warden API";
        document.Info.Version = "v1";
        document.Info.Description = "Real-time health status of all monitored service pairs.";
        return Task.CompletedTask;
    });
});

WebApplication app = builder.Build();

// Behind a reverse proxy with HTTPS on the same computer, like the README recommends, the address and the protocol of the browser count.
// Only then is the cookie of the dashboard sent over HTTPS alone, and redirects lead to the right address. Proxies on other computers
// are not trusted, so nobody can pretend to use HTTPS or another address.
app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost
});

// The documentation of the API is only needed for development. It should not be public.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}

app.UseDashboard();

// Live: The process answers. Ready: It also monitors all pairs. Without live and ready: It can also send emails.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false, ResponseWriter = MonitoringHealthCheck.WriteResponseAsync });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Name == "monitoring", ResponseWriter = MonitoringHealthCheck.WriteResponseAsync });
app.MapHealthChecks("/health", new HealthCheckOptions { ResponseWriter = MonitoringHealthCheck.WriteResponseAsync });
app.MapControllers();
app.Run();
return 0;
