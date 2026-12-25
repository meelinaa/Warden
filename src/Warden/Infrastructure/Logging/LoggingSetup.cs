using System.Runtime.Versioning;
using Microsoft.Extensions.Logging.EventLog;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;

namespace Warden.Infrastructure.Logging;

/// <summary>
/// Sets up the log. The levels and targets (console and files) come from the section "Serilog" in the configuration.
/// If Warden runs as a Windows service, warnings and errors also go to the Windows event log.
/// </summary>
public static class LoggingSetup
{
    public static void AddWardenLogging(this IHostApplicationBuilder builder)
    {
        // The configuration can use the folder of Warden as %WARDEN_FOLDER%. For a Windows service,
        // a relative path would start in C:\Windows\System32 instead.
        string folder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        Environment.SetEnvironmentVariable("WARDEN_FOLDER", folder);

        // Serilog replaces the default targets, for example the console. It receives all entries and chooses the level itself.
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.Services.AddSingleton<ILoggerProvider>(_ => new SerilogLoggerProvider(CreateLogger(builder.Configuration, folder), dispose: true));

        if (OperatingSystem.IsWindows())
            ConfigureEventLog(builder.Services);
    }

    private static Logger CreateLogger(IConfiguration configuration, string folder)
    {
        // Without these levels, every web request, every health check and every failed request to /health would be logged.
        // The configuration comes last, so it can change them.
        LoggerConfiguration config = new LoggerConfiguration()
            .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
            .MinimumLevel.Override("System.Net.Http.HttpClient", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.Extensions.Diagnostics.HealthChecks", LogEventLevel.Fatal)
            .ReadFrom.Configuration(configuration);

        // Without any targets, for example with an old appsettings.json, the log would be lost without a message.
        if (!configuration.GetSection("Serilog:WriteTo").Exists())
        {
            config.WriteTo.Console()
                .WriteTo.File(Path.Combine(folder, "logs", "warden-.log"), rollingInterval: RollingInterval.Day);
        }

        return config.CreateLogger();
    }

    /// <summary>
    /// Configures the event log. For a Windows service, AddWindowsService adds it later.
    /// It is used even if the log files cannot be written.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void ConfigureEventLog(IServiceCollection services)
    {
        services.PostConfigure<EventLogSettings>(settings =>
        {
            settings.SourceName = ""; // The default source exists on every Windows computer. Only an administrator could create an own one.
            settings.Filter = (category, level) => level >= LogLevel.Warning
                && !category.StartsWith("Microsoft.Extensions.Diagnostics.HealthChecks"); // Would be repeated with every request to /health.
        });
    }
}
