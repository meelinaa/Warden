using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Warden.IntegrationTests;

/// <summary>
/// Tests the log with the delivered configuration for production. Without a log file, nothing would be saved
/// when Warden runs as a Windows service.
/// </summary>
public class LoggingTests
{
    /// <summary>
    /// Starts Warden like in production, with other settings for this test. UseSetting is not suitable here:
    /// It also adds empty values for the parent sections, which Serilog treats as a log target without a name.
    /// </summary>
    private static WebApplicationFactory<Program> CreateFactory(params (string Key, string Value)[] settings)
        => new WardenApplicationFactory().WithWebHostBuilder(builder => builder
            .UseEnvironment("Production")
            .ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                settings.Select(setting => KeyValuePair.Create(setting.Key, (string?)setting.Value)))));

    // [R]IGHT: The log is saved next to the app and not in the current folder, which is C:\Windows\System32 for a Windows service
    [Fact]
    public void Log_IsSavedNextToTheApp()
    {
        // Arrange
        using var otherFolder = new OtherCurrentFolder();
        var message = $"probe {Guid.NewGuid()}";

        // Act
        using (var factory = CreateFactory())
            factory.Services.GetRequiredService<ILogger<LoggingTests>>().LogInformation("{Message}", message);

        // Assert
        var files = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "logs"), "warden-*.log");
        Assert.Contains(files, file => ReadShared(file).Contains(message));
    }

    // [R]IGHT: The admin can choose another file, for example on another drive
    [Fact]
    public void Log_IsSavedInConfiguredFile()
    {
        // Arrange
        var folder = Path.Combine(Path.GetTempPath(), $"warden-test-{Guid.NewGuid():N}");

        try
        {
            // Act
            using (var factory = CreateFactory(("Serilog:WriteTo:1:Args:path", Path.Combine(folder, "my-.log"))))
                factory.Services.GetRequiredService<ILogger<LoggingTests>>().LogInformation("probe");

            // Assert
            var file = Assert.Single(Directory.GetFiles(folder));
            Assert.StartsWith("my-2", Path.GetFileName(file)); // The date follows
            Assert.Contains("probe", File.ReadAllText(file));
        }
        finally
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
    }

    // [B]OUNDARY: Every check would cause several entries from the HttpClient, so only its warnings are saved
    [Theory]
    [InlineData("Warden.Application.Monitoring.Worker", true)]
    [InlineData("Microsoft.Hosting.Lifetime", true)]
    [InlineData("System.Net.Http.HttpClient.Default.LogicalHandler", false)]
    [InlineData("Microsoft.AspNetCore.Hosting.Diagnostics", false)]
    public void Information_IsOnlyLoggedForImportantCategories(string category, bool expected)
    {
        // Arrange
        using var factory = CreateFactory();

        // Act
        var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger(category);

        // Assert
        Assert.Equal(expected, logger.IsEnabled(LogLevel.Information));
        Assert.True(logger.IsEnabled(LogLevel.Warning));
    }

    // [B]OUNDARY: While Warden is unhealthy, every request to /health would cause an error in the log.
    // The answer already contains the problem, and its cause is logged elsewhere.
    [Fact]
    public void FailedHealthRequests_AreNotLogged()
    {
        // Arrange
        using var factory = CreateFactory();

        // Act
        var logger = factory.Services.GetRequiredService<ILoggerFactory>()
            .CreateLogger("Microsoft.Extensions.Diagnostics.HealthChecks.DefaultHealthCheckService");

        // Assert
        Assert.False(logger.IsEnabled(LogLevel.Error));
    }

    // [R]IGHT: The level can be changed in the configuration, also to a lower one than the default of .NET
    [Theory]
    [InlineData("Error", LogLevel.Warning, LogLevel.Error)]
    [InlineData("Debug", LogLevel.Trace, LogLevel.Debug)]
    [InlineData("Verbose", LogLevel.None, LogLevel.Trace)]
    public void Level_IsReadFromConfiguration(string level, LogLevel disabled, LogLevel enabled)
    {
        // Arrange
        using var factory = CreateFactory(("Serilog:MinimumLevel:Default", level));

        // Act
        var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Warden.Test");

        // Assert
        Assert.False(logger.IsEnabled(disabled));
        Assert.True(logger.IsEnabled(enabled));
    }

    /// <summary>
    /// Reads a file that another host may still be using.
    /// </summary>
    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
