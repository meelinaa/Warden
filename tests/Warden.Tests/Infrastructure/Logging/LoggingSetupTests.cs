using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.EventLog;
using Microsoft.Extensions.Options;
using Serilog.Extensions.Logging;
using Warden.Domain.Monitoring;
using Warden.Infrastructure.Logging;
using Warden.Infrastructure.Monitoring.Targets;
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

    // [B]OUNDARY: Without log settings, the same defaults apply. Otherwise, every failed health check would cause a long stack trace.
    // The configuration can still change them.
    [Theory]
    [InlineData("System.Net.Http.HttpClient.Default.LogicalHandler", null, LogLevel.Information, LogLevel.Warning)]
    [InlineData("Microsoft.AspNetCore.Hosting.Diagnostics", null, LogLevel.Information, LogLevel.Warning)]
    [InlineData("Microsoft.Extensions.Diagnostics.HealthChecks.DefaultHealthCheckService", null, LogLevel.Error, LogLevel.Critical)]
    [InlineData("Warden.Application.Monitoring.Worker", null, LogLevel.Debug, LogLevel.Information)]
    [InlineData("System.Net.Http.HttpClient.Default.LogicalHandler", "System.Net.Http.HttpClient", LogLevel.Trace, LogLevel.Debug)]
    public void AddWardenLogging_HasDefaultLevels(string category, string? overrideToDebug, LogLevel disabled, LogLevel enabled)
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(null);
        if (overrideToDebug is not null)
            builder.Configuration.AddInMemoryCollection([KeyValuePair.Create($"Serilog:MinimumLevel:Override:{overrideToDebug}", (string?)"Debug")]);
        builder.AddWardenLogging();

        // Act
        using var host = builder.Build();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(category);

        // Assert
        Assert.Equal((false, true), (logger.IsEnabled(disabled), logger.IsEnabled(enabled)));
    }

    // [R]IGHT: The log file is easy to read. Names and states are not in quotes.
    [Fact]
    public void AddWardenLogging_SavesReadableText()
    {
        // Arrange
        var target = $"Service {Guid.NewGuid()}";
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.AddWardenLogging();

        // Act
        using (var host = builder.Build())
        {
            var log = new TargetLog(host.Services.GetRequiredService<ILogger<LoggingSetupTests>>(), target, TimeProvider.System);
            log.WriteCheck(new CheckReport(HealthStatus.Running));
            log.WriteCheck(new CheckReport(HealthStatus.Crashed, "It does not answer."));
        }

        // Assert
        var lines = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "logs"), "warden-*.log").SelectMany(File.ReadLines).ToList();
        Assert.Single(lines, line => line.EndsWith($" [INF] {target}: Running"));
        Assert.Single(lines, line => line.EndsWith($" [WRN] {target}: Crashed. It does not answer."));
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
            host.Services.GetRequiredService<ILogger<LoggingSetupTests>>().LogInformation("Pair '{PairName}': {Status}", "Shop", HealthStatus.Running);

        // Assert
        Assert.Contains(provider.Logger.Entries, entry => entry.Message == "Pair 'Shop': Running");
    }

    // [B]OUNDARY: The event log only contains warnings and errors, but not those for requests to /health. They would be repeated
    // all the time. The default source exists on every Windows computer. An own source could only be created by an administrator.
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
            Assert.False(settings.Filter!("Microsoft.Extensions.Diagnostics.HealthChecks.DefaultHealthCheckService", LogLevel.Error));
        }
    }

    // [I]NVERSE: In the console, every entry only appears once. Only Serilog writes to the console.
    [Fact]
    public void AddWardenLogging_RemovesDefaultTargets()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();

        // Act
        builder.AddWardenLogging();

        // Assert
        using var host = builder.Build();
        Assert.IsType<SerilogLoggerProvider>(Assert.Single(host.Services.GetServices<ILoggerProvider>()));
    }
}
