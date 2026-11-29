using Docker.DotNet;
using Scalar.AspNetCore;
using Serilog;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;
using Warden.Application.Notifications;
using Warden.Infrastructure.Monitoring;
using Warden.Infrastructure.Notifications;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.Services.AddSerilog(config =>
{
    config.ReadFrom.Configuration(builder.Configuration)
          .WriteTo.Console();
});

string dockerConfigurationPath;

#if WINDOWS
    dockerConfigurationPath = "npipe://./pipe/docker_engine";
#elif LINUX
    dockerConfigurationPath = "unix:///var/run/docker.sock";
#else
    dockerConfigurationPath = "npipe://./pipe/docker_engine";
#endif

DockerClient client = new DockerClientConfiguration(new Uri(dockerConfigurationPath)).CreateClient();
builder.Services.AddSingleton<IDockerClient>(client);

builder.Services.Configure<MonitorSettings>(builder.Configuration.GetSection("MonitorSettings"));
builder.Services.AddSingleton<IMonitorTargetFactory, MonitorTargetFactory>();
builder.Services.AddSingleton<PairManager>();
builder.Services.AddSingleton<IEmailNotifier, SmtpEmailNotifier>();

// Configure default HttpClient with a timeout for health checks
builder.Services.AddHttpClient(Microsoft.Extensions.Options.Options.DefaultName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(5);
});

// Run as a Windows Service
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "Warden Monitor";
});

// When Warden is stopped, a running switch between the services must be completed. Otherwise, possibly none of them is running.
// Windows services can need up to 3 minutes for it: stop the main service, stop an unhealthy fallback and start it again,
// with up to 1 minute each. Without a running switch, Warden stops at once.
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromMinutes(3));

builder.Services.AddHostedService<Worker>();
builder.Services.AddControllers();
// Register health checks service required for MapHealthChecks
builder.Services.AddHealthChecks();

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
app.MapOpenApi();
app.MapScalarApiReference();
app.MapHealthChecks("/health");
app.MapControllers();
app.Run();
