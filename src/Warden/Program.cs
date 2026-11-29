using Docker.DotNet;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Scalar.AspNetCore;
using Warden.Api.HealthChecks;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;
using Warden.Application.Notifications;
using Warden.Infrastructure.Logging;
using Warden.Infrastructure.Maintenance;
using Warden.Infrastructure.Monitoring;
using Warden.Infrastructure.Notifications;

// The settings are next to the app. By default, they would be read from the current folder, which depends on how
// Warden is started. In the wrong folder, Warden would start without settings and monitor nothing.
WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});
builder.AddWardenLogging();

// Uses the local Docker: a named pipe on Windows and a Unix socket on Linux.
builder.Services.AddSingleton<IDockerClient>(_ => new DockerClientConfiguration().CreateClient());

// Warden does not start with a wrong configuration. Without ErrorOnUnknownConfiguration, a typo in the name of a setting
// would have no effect, and a value that cannot be read would even remove the whole pair without a message.
builder.Services.AddSingleton<IValidateOptions<MonitorSettings>>(new MonitorSettingsValidator(OperatingSystem.IsWindows()));
builder.Services.AddOptions<MonitorSettings>()
    .Bind(builder.Configuration.GetSection("MonitorSettings"), options => options.ErrorOnUnknownConfiguration = true)
    .ValidateOnStart();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IMonitorTargetFactory, MonitorTargetFactory>();
builder.Services.AddSingleton<PairManager>();
builder.Services.AddSingleton<SmtpEmailNotifier>();
builder.Services.AddSingleton(services => new EmailStatus(services.GetRequiredService<SmtpEmailNotifier>()));
builder.Services.AddSingleton<IEmailNotifier>(services => services.GetRequiredService<EmailStatus>());
builder.Services.AddSingleton<IMaintenanceMode>(services =>
    ActivatorUtilities.CreateInstance<MaintenanceFile>(services, Path.Combine(AppContext.BaseDirectory, "maintenance.txt")));

// Configure default HttpClient with a timeout for health checks
builder.Services.AddHttpClient(Options.DefaultName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(5);
});

// Run as a Windows Service
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "Warden Monitor";
});

// When Warden is stopped, a running switch between the services must be completed. Otherwise, possibly none of them is running.
// Windows services can need up to 3 minutes for it, with up to 1 minute for each step. A failover stops the main service,
// stops an unhealthy fallback and starts it again. A recovery stops the main service, starts it and then has to stop it again. After that, Warden needs up to 30 seconds to send its emails. Normally, it stops at once.
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromMinutes(4));

builder.Services.AddHostedService<Worker>();
builder.Services.AddHostedService<EmailCheck>();
builder.Services.AddControllers();
builder.Services.AddHealthChecks()
    .AddCheck<MonitoringHealthCheck>("monitoring")
    .AddCheck<EmailHealthCheck>("email");

// Register OpenAPI – the native .NET 10 solution for typed schema generation from controller attributes and DTOs.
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

// The documentation of the API is only needed for development. It should not be public.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}

// Live: The process answers. Ready: It also monitors all pairs. Without live and ready: It can also send emails.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false, ResponseWriter = MonitoringHealthCheck.WriteResponseAsync });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Name == "monitoring", ResponseWriter = MonitoringHealthCheck.WriteResponseAsync });
app.MapHealthChecks("/health", new HealthCheckOptions { ResponseWriter = MonitoringHealthCheck.WriteResponseAsync });
app.MapControllers();
app.Run();
