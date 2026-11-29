using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.EventLog;
using Microsoft.Extensions.Options;
using Warden.Infrastructure.Logging;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Infrastructure.Logging;

public class LoggingSetupTests
{
    // [E]RROR: Without log settings, for example after an update with an old appsettings.json, the log must still be saved
    [Fact]
    public void AddWardenLogging_SavesLog_WithoutConfiguration()
    {
        // Arrange
        var message = $"probe {Guid.NewGuid()}";
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.AddWardenLogging();

        // Act
        using (var host = builder.Build())
            host.Services.GetRequiredService<ILogger<LoggingSetupTests>>().LogInformation("{Message}", message);

        // Assert
        var files = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "logs"), "warden-*.log");
        Assert.Contains(files, file => File.ReadAllText(file).Contains(message));
    }

    // [R]IGHT: Other log targets receive all entries as well. For a Windows service, this is the event log.
    [Fact]
    public void AddWardenLogging_AlsoWritesToOtherTargets()
    {
        // Arrange
        var provider = new CapturingLoggerProvider();
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.AddWardenLogging();
        builder.Logging.AddProvider(provider);

        // Act
        using (var host = builder.Build())
            host.Services.GetRequiredService<ILogger<LoggingSetupTests>>().LogInformation("probe");

        // Assert
        Assert.Contains(provider.Logger.Entries, entry => entry.Message == "probe");
    }

    // [B]OUNDARY: The event log only contains warnings and errors. The default source exists on every Windows computer.
    // An own source could only be created by an administrator.
    [Fact]
    public void AddWardenLogging_OnlyWritesWarningsToEventLog()
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.AddWardenLogging();
        builder.Services.Configure<EventLogSettings>(settings => settings.SourceName = "Warden"); // Like AddWindowsService

        // Act
        using var host = builder.Build();
        var settings = host.Services.GetRequiredService<IOptions<EventLogSettings>>().Value;

        // Assert
        if (OperatingSystem.IsWindows())
        {
            Assert.True(string.IsNullOrEmpty(settings.SourceName));
            Assert.False(settings.Filter!("Warden", LogLevel.Information));
            Assert.True(settings.Filter!("Warden", LogLevel.Warning));
        }
    }

    // [I]NVERSE: In the console, every entry only appears once. The console is already covered by Serilog.
    [Fact]
    public void AddWardenLogging_RemovesDefaultTargets()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();

        // Act
        builder.AddWardenLogging();

        // Assert
        Assert.DoesNotContain(builder.Services, service => service.ServiceType == typeof(ILoggerProvider));
    }
}
