using Warden.Api.Dashboard;
using Warden.Application.Configuration;
using Warden.Infrastructure.CommandLine;
using Warden.Infrastructure.Logging;
using Warden.Setup;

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
builder.AddMonitorSettings();
builder.AddMonitoring();
builder.AddNotifications();
builder.AddStorage();
builder.AddHosting();
builder.AddApi();
builder.AddDashboard();
builder.AddWardenHealthChecks();

WebApplication app = builder.Build();

app.UseReverseProxy();
app.UseDashboard();
app.MapWardenHealthChecks();
app.MapApi();
app.Run();
return 0;
