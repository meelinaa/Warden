using System.Runtime.Versioning;
using Microsoft.Extensions.Logging.EventLog;
using Serilog;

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

        builder.Logging.ClearProviders(); // Serilog already writes to the console.
        if (OperatingSystem.IsWindows())
            ConfigureEventLog(builder.Services);

        builder.Services.AddSerilog(config =>
        {
            config.ReadFrom.Configuration(builder.Configuration);

            // Without any targets, for example with an old appsettings.json, the log would be lost without a message.
            if (!builder.Configuration.GetSection("Serilog:WriteTo").Exists())
            {
                config.WriteTo.Console()
                    .WriteTo.File(Path.Combine(folder, "logs", "warden-.log"), rollingInterval: RollingInterval.Day);
            }
        },
        preserveStaticLogger: true, // Every host has its own logger. Otherwise, tests that run in parallel would share one.
        writeToProviders: true); // Also writes to the event log.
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
            settings.Filter = (_, level) => level >= LogLevel.Warning;
        });
    }
}
