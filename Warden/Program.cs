using Docker.DotNet;
using Serilog;
using Warden;
using Warden.Monitoring;
using Warden.Notification;
using Warden.StateMachine;
using Warden.Models;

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
builder.Services.AddSingleton(client);

builder.Services.Configure<MonitorSettings>(builder.Configuration.GetSection("MonitorSettings"));
builder.Services.AddSingleton<MonitorTargetFactory>();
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

builder.Services.AddHostedService<Worker>();
builder.Services.AddControllers();
// Register health checks service required for MapHealthChecks
builder.Services.AddHealthChecks();

WebApplication app = builder.Build();
app.MapHealthChecks("/health");
app.MapControllers();
app.Run();
