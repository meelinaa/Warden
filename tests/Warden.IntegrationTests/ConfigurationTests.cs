using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;

namespace Warden.IntegrationTests;

/// <summary>
/// Tests that Warden does not start with a wrong configuration. No real service is ever monitored:
/// The base factory removes all configured pairs, and the host stops before the worker starts.
/// </summary>
public class ConfigurationTests
{
    /// <summary>
    /// Returns the error that prevents the start, or null if the host starts. If it fails very quickly, WebApplicationFactory
    /// sometimes only finds a host that has already been disposed. The real error is then lost, so the start is repeated.
    /// </summary>
    private static Exception? GetStartError(Action<IWebHostBuilder> configure, string? dataFolder = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var baseFactory = new WardenApplicationFactory { DataFolder = dataFolder };
            using var factory = baseFactory.WithWebHostBuilder(configure);
            var error = Record.Exception(() => factory.CreateClient());
            if (error is not ObjectDisposedException || attempt == 10)
                return error;
        }
    }

    // [R]IGHT: The configuration that is delivered with Warden is valid. It contains no pairs. Otherwise, Warden would take them over at
    // its first start and monitor services that do not exist. Pairs are added in the dashboard.
    [Fact]
    public void DeliveredConfiguration_IsValid()
    {
        // Arrange
        using var factory = new WardenApplicationFactory();
        var section = factory.Services.GetRequiredService<IConfiguration>().GetSection("MonitorSettings");
        var settings = section.Get<MonitorSettings>(options => options.ErrorOnUnknownConfiguration = true)!;

        // Act
        var result = new MonitorSettingsValidator(isWindows: true).Validate(null, settings);

        // Assert
        Assert.Empty(settings.MonitorPairs);
        Assert.Null(result.FailureMessage);
    }

    // [R]IGHT: The settings are next to the app. The current folder depends on how Warden is started, for example it is "/"
    // for systemd. There, Warden would not find its settings and would monitor nothing.
    // The test host always sets a folder, so only tests/smoke-test.sh can check that the app really uses this one.
    [Fact]
    public void SettingsFolder_IsAppFolder_NotCurrentFolder()
    {
        // Arrange
        using var otherFolder = new OtherCurrentFolder();

        // Act & Assert
        Assert.Equal(AppContext.BaseDirectory, SettingsFolder.Find([]));
    }

    // [I]NVERSE: Like for every .NET app, another folder can be set. The command line is the most important source.
    [Fact]
    public void SettingsFolder_CanBeSet()
    {
        try
        {
            // Act
            Environment.SetEnvironmentVariable("ASPNETCORE_CONTENTROOT", "from-aspnetcore");
            var fromAspNetCore = SettingsFolder.Find([]);
            Environment.SetEnvironmentVariable("DOTNET_CONTENTROOT", "from-dotnet");
            var fromDotNet = SettingsFolder.Find([]);
            var fromArguments = SettingsFolder.Find(["--urls=http://localhost:5000", "--contentRoot=from-arguments"]);

            // Assert
            Assert.Equal(("from-aspnetcore", "from-dotnet", "from-arguments"), (fromAspNetCore, fromDotNet, fromArguments));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_CONTENTROOT", null);
            Environment.SetEnvironmentVariable("DOTNET_CONTENTROOT", null);
        }
    }

    // [I]NVERSE: If a folder is set, only its settings count. Otherwise, Warden could work with the example pairs next to the app.
    [Fact]
    public void Configuration_IsOnlyReadFromOtherFolder_WhenItIsSet()
    {
        // Arrange: The test host sets the folder with --contentRoot
        using var otherFolder = new OtherCurrentFolder();
        File.WriteAllText("appsettings.json", "{ \"MonitorSettings\": { \"AlertCooldownMinutes\": 7 } }");
        using var baseFactory = new WardenApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.UseContentRoot(Directory.GetCurrentDirectory()));

        // Act
        var section = factory.Services.GetRequiredService<IConfiguration>().GetSection("MonitorSettings");

        // Assert
        Assert.Equal("7", section["AlertCooldownMinutes"]);
        Assert.Empty(section.GetSection("MonitorPairs").GetChildren());
    }

    // [R]IGHT: The password must not be in appsettings.json, so it can come from somewhere else, for example an environment variable.
    // The delivered configuration contains no login.
    [Fact]
    public void SmtpLogin_ComesFromOtherConfigurationSource()
    {
        // Arrange
        using var baseFactory = new WardenApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MonitorSettings:Smtp:Username"] = "warden",
                ["MonitorSettings:Smtp:Password"] = "secret"
            })));

        // Act
        var defaultSmtp = baseFactory.Services.GetRequiredService<IOptions<MonitorSettings>>().Value.Smtp;
        var smtp = factory.Services.GetRequiredService<IOptions<MonitorSettings>>().Value.Smtp;

        // Assert
        Assert.Equal((null, null, SmtpSecurity.Auto, true),
            (defaultSmtp.Username, defaultSmtp.Password, defaultSmtp.Security, defaultSmtp.CheckCertificateRevocation));
        Assert.Equal(("warden", "secret"), (smtp.Username, smtp.Password));
    }

    // [R]IGHT: Windows services can be used on Windows, but a Warden on another system does not start with them.
    // Without the worker, the service of this pair is never used.
    [Fact]
    public void Host_OnlyAcceptsWindowsServices_OnWindows()
    {
        // Act
        var error = GetStartError(builder => builder.ConfigureTestServices(services =>
        {
            services.Remove(services.Single(service => service.ImplementationType == typeof(Worker)));
            services.PostConfigure<MonitorSettings>(settings => settings.MonitorPairs.Add(new MonitorPairConfig
            {
                Name = "Shop",
                Main = new MonitorTargetConfig { Type = "WindowsService", ServiceName = "Warden-Test-Missing" },
                Fallback = new MonitorTargetConfig { Type = "None" }
            }));
        }));

        // Assert
        if (OperatingSystem.IsWindows())
            Assert.Null(error);
        else
            Assert.Contains("The type WindowsService is only available on Windows.", Assert.IsType<OptionsValidationException>(error).Message);
    }

    // [E]RROR: The settings are checked at the start, not only when they are used
    [Fact]
    public void Host_DoesNotStart_WhenSettingsAreInvalid()
    {
        // Act
        var error = GetStartError(builder => builder.ConfigureTestServices(services =>
            services.PostConfigure<MonitorSettings>(settings => settings.MonitorPairs.Add(new MonitorPairConfig { Name = "Broken" }))));

        // Assert
        Assert.Contains("Pair 'Broken', Main: The type '' is unknown", Assert.IsType<OptionsValidationException>(error).Message);
    }

    // [E]RROR: The settings are checked first, so a mistake in them changes nothing in the data folder. Later, the pairs would
    // find the same mistake, but the state from before the restart has already been loaded then.
    [Fact]
    public void Host_DoesNotTouchItsData_WhenSettingsAreInvalid()
    {
        // Arrange: Warden renames a damaged file when it loads it.
        var folder = Directory.CreateTempSubdirectory("warden-test-");
        try
        {
            var checkpoint = Path.Combine(folder.FullName, "checkpoint.json");
            File.WriteAllText(checkpoint, "damaged");

            // Act
            var error = GetStartError(builder => builder.UseSetting("MonitorSettings:AlertCooldown", "5"), folder.FullName);

            // Assert
            Assert.NotNull(error);
            Assert.Equal([checkpoint], Directory.GetFiles(folder.FullName));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    // [E]RROR: A typo in a setting would have no effect. A value that cannot be read would even remove the whole pair without a message.
    [Theory]
    [InlineData("MonitorSettings:AlertCooldown", "5", "'AlertCooldown'")]
    [InlineData("MonitorSettings:MonitorPairs:0:AutomaticRecvery", "false", "'AutomaticRecvery'")]
    [InlineData("MonitorSettings:MonitorPairs:0:HealthCheckIntervalSeconds", "5s", "'5s'")]
    [InlineData("MonitorSettings:MonitorPairs:0:AutomaticRecovery", "no", "'no'")]
    [InlineData("MonitorSettings:Smtp:Security", "Ssl", "'Ssl'")]
    public void Host_DoesNotStart_WhenSettingCannotBeRead(string key, string value, string expectedText)
    {
        // Act
        var error = GetStartError(builder => builder.UseSetting(key, value));

        // Assert
        Assert.Contains(expectedText, Assert.IsType<InvalidOperationException>(error).ToString());
    }
}
