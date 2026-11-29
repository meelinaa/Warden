using Warden.Application.Configuration;

namespace Warden.Tests.Application.Configuration;

public class MonitorSettingsValidatorTests
{
    private readonly MonitorSettingsValidator _sut = new(isWindows: true);

    private static MonitorTargetConfig WindowsService(string name) => new() { Type = "WindowsService", ServiceName = name };

    private static MonitorTargetConfig Container(string name) => new() { Type = "Docker", ContainerName = name };

    private static MonitorPairConfig CreatePair(string name = "OrderService")
        => new() { Name = name, Main = WindowsService($"{name}.Main"), Fallback = WindowsService($"{name}.Fallback") };

    /// <summary>
    /// Checks the pairs and returns all errors.
    /// </summary>
    private IEnumerable<string> Validate(params MonitorPairConfig[] pairs)
        => Validate(new MonitorSettings { MonitorPairs = [.. pairs] });

    private IEnumerable<string> Validate(MonitorSettings settings) => _sut.Validate(null, settings).Failures ?? [];

    // [R]IGHT: Every type and every allowed combination is accepted
    [Fact]
    public void Validate_AcceptsValidConfiguration()
    {
        // Arrange
        var pairs = new[]
        {
            CreatePair(),
            new MonitorPairConfig { Name = "Shop", Main = Container("shop-main"), Fallback = Container("shop-fallback") },
            new MonitorPairConfig
            {
                Name = "Website",
                Main = new MonitorTargetConfig { Type = "Ping", HealthCheckUrl = "https://example.com" },
                Fallback = new MonitorTargetConfig { Type = "None" }
            }
        };
        pairs[0].Main.HealthCheckUrl = "http://localhost:5001/health";

        // Act & Assert
        Assert.Empty(Validate(pairs));
    }

    // [B]OUNDARY: Without pairs, Warden still starts. The worker logs a warning.
    [Fact]
    public void Validate_AcceptsEmptyConfiguration()
    {
        // Act & Assert
        Assert.Empty(Validate());
    }

    // [B]OUNDARY: The smallest allowed values are valid
    [Fact]
    public void Validate_AcceptsSmallestValues()
    {
        // Arrange
        var pair = CreatePair();
        pair.HealthCheckIntervalSeconds = 1;
        pair.FailureThreshold = 1;
        pair.RecoveryThreshold = 1;
        pair.PendingTimeoutSeconds = 1;
        pair.RecoveryDelaySeconds = 1;

        // Act & Assert
        Assert.Empty(Validate(new MonitorSettings { AlertCooldownMinutes = 0, MonitorPairs = [pair] }));
    }

    public static TheoryData<Action<MonitorPairConfig>, string> InvalidPairs => new()
    {
        { pair => pair.HealthCheckIntervalSeconds = 0, "Pair 'OrderService': HealthCheckIntervalSeconds must be between 1 and 86400, not 0." },
        { pair => pair.HealthCheckIntervalSeconds = 86401, "Pair 'OrderService': HealthCheckIntervalSeconds must be between 1 and 86400, not 86401." },
        { pair => pair.FailureThreshold = 0, "Pair 'OrderService': FailureThreshold must be at least 1, not 0." },
        { pair => pair.RecoveryThreshold = -1, "Pair 'OrderService': RecoveryThreshold must be at least 1, not -1." },
        { pair => pair.PendingTimeoutSeconds = 0, "Pair 'OrderService': PendingTimeoutSeconds must be at least 1, not 0." },
        { pair => pair.RecoveryDelaySeconds = 0, "Pair 'OrderService': RecoveryDelaySeconds must be at least 1, not 0." },
        { pair => pair.Main.ServiceName = " ", "Pair 'OrderService', Main: ServiceName is missing." },
        { pair => pair.Fallback.ServiceName = null!, "Pair 'OrderService', Fallback: ServiceName is missing." },
        { pair => pair.Fallback = Container(""), "Pair 'OrderService', Fallback: ContainerName is missing." },
        { pair => pair.Main = new MonitorTargetConfig { Type = "Ping" }, "Pair 'OrderService', Main: HealthCheckUrl is missing." },
        { pair => pair.Main = new MonitorTargetConfig { Type = "None" }, "Pair 'OrderService', Main: The type None is only allowed for the fallback." },
        {
            pair => pair.Main.HealthCheckUrl = "localhost:5001/health",
            "Pair 'OrderService', Main: HealthCheckUrl 'localhost:5001/health' is not valid. It must start with http:// or https://."
        },
        {
            pair => pair.Fallback.HealthCheckUrl = "ftp://localhost",
            "Pair 'OrderService', Fallback: HealthCheckUrl 'ftp://localhost' is not valid. It must start with http:// or https://."
        }
    };

    // [E]RROR: Every mistake in a pair is reported with the pair and the setting
    [Theory]
    [MemberData(nameof(InvalidPairs), DisableDiscoveryEnumeration = true)]
    public void Validate_ReportsMistakeInPair(Action<MonitorPairConfig> change, string expectedError)
    {
        // Arrange
        var pair = CreatePair();
        change(pair);

        // Act
        var errors = Validate(pair);

        // Assert
        Assert.Equal([expectedError], errors);
    }

    // [R]IGHT: A login is possible with every encryption
    [Theory]
    [InlineData(SmtpSecurity.Auto)]
    [InlineData(SmtpSecurity.StartTls)]
    [InlineData(SmtpSecurity.SslOnConnect)]
    public void Validate_AcceptsLogin_WithEncryption(SmtpSecurity security)
    {
        // Arrange
        var settings = new MonitorSettings { Smtp = new SmtpSettings { Security = security, Username = "warden", Password = "secret" } };

        // Act & Assert
        Assert.Empty(Validate(settings));
    }

    // [E]RROR: An incomplete login or a password without encryption is only noticed during an outage, so Warden does not start
    [Theory]
    [InlineData(SmtpSecurity.StartTls, "warden", "", "Smtp: Username and Password must either both be set or both be empty.")]
    [InlineData(SmtpSecurity.StartTls, null, "secret", "Smtp: Username and Password must either both be set or both be empty.")]
    [InlineData(SmtpSecurity.None, "warden", "secret",
        "Smtp: With Security 'None', the password would be sent without encryption. Use StartTls or SslOnConnect.")]
    [InlineData((SmtpSecurity)4, null, null, "Smtp: Security '4' is unknown. Valid values: Auto, StartTls, SslOnConnect, None.")]
    public void Validate_ReportsMistakeInSmtpSecurity(SmtpSecurity security, string? username, string? password, string expectedError)
    {
        // Arrange
        var settings = new MonitorSettings { Smtp = new SmtpSettings { Security = security, Username = username, Password = password } };

        // Act & Assert
        Assert.Equal([expectedError], Validate(settings));
    }

    // [E]RROR: Only the exact type names are valid, not similar ones or numbers. Missing types are reported as well.
    [Theory]
    [InlineData("NotDockerAtAll")]
    [InlineData("Dokcer")]
    [InlineData("windows")]
    [InlineData("1")]
    [InlineData("Ping,None")]
    [InlineData("")]
    [InlineData(null)]
    public void Validate_ReportsUnknownType(string? type)
    {
        // Arrange
        var pair = CreatePair();
        pair.Main.Type = type!;

        // Act
        var errors = Validate(pair);

        // Assert
        Assert.Equal([$"Pair 'OrderService', Main: The type '{type}' is unknown. Valid types: WindowsService, Docker, Ping, None."], errors);
    }

    // [E]RROR: Windows services do not exist on Linux. Docker and the other types work there as well.
    [Fact]
    public void Validate_ReportsWindowsServices_OnLinux()
    {
        // Arrange
        var windowsPair = CreatePair();
        var dockerPair = new MonitorPairConfig { Name = "Shop", Main = Container("shop-main"), Fallback = new MonitorTargetConfig { Type = "None" } };
        var settings = new MonitorSettings { MonitorPairs = [windowsPair, dockerPair] };

        // Act
        var errors = new MonitorSettingsValidator(isWindows: false).Validate(null, settings).Failures;

        // Assert
        Assert.Equal(
            [
                "Pair 'OrderService', Main: The type WindowsService is only available on Windows.",
                "Pair 'OrderService', Fallback: The type WindowsService is only available on Windows."
            ],
            errors);
    }

    // [B]OUNDARY: Upper and lower case do not matter for types
    [Theory]
    [InlineData("windowsservice")]
    [InlineData("WINDOWSSERVICE")]
    public void Validate_IgnoresCaseOfType(string type)
    {
        // Arrange
        var pair = CreatePair();
        pair.Main.Type = type;

        // Act & Assert
        Assert.Empty(Validate(pair));
    }

    // [E]RROR: A pair without a name is identified by its position
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(null)]
    public void Validate_ReportsMissingNames(string? name)
    {
        // Arrange
        var first = CreatePair();
        var second = CreatePair("Shop");
        var third = CreatePair("Payment");
        second.Name = name!;
        third.Name = name!;

        // Act
        var errors = Validate(first, second, third);

        // Assert
        Assert.Equal(["Pair number 2: Name is missing.", "Pair number 3: Name is missing."], errors);
    }

    // [E]RROR: The API would only show one of two pairs with the same name
    [Theory]
    [InlineData("Shop")]
    [InlineData("SHOP")]
    public void Validate_ReportsDuplicateNames(string otherName)
    {
        // Arrange
        var first = CreatePair("Shop");
        var second = CreatePair("Payment");
        second.Name = otherName;

        // Act
        var errors = Validate(first, second);

        // Assert
        Assert.Equal(["The pair name 'Shop' is used 2 times. Each pair needs its own name. Upper and lower case do not matter."], errors);
    }

    // [E]RROR: Pairs that share a service would start and stop it against each other. Windows ignores the case of service names.
    [Fact]
    public void Validate_ReportsServiceThatIsUsedTwice()
    {
        // Arrange
        var first = CreatePair("Shop");
        var second = CreatePair("Payment");
        first.Fallback = WindowsService("Backup");
        second.Fallback = WindowsService("BACKUP");

        // Act
        var errors = Validate(first, second);

        // Assert
        Assert.Equal(
            ["'Backup' is used more than once (Pair 'Shop', Fallback and Pair 'Payment', Fallback). Each service and each container "
                + "can only be used once. Otherwise, it would be started and stopped for different reasons."],
            errors);
    }

    // [E]RROR: The main service and its fallback must be different. Docker distinguishes the case of container names.
    [Theory]
    [InlineData("shop", 1)]
    [InlineData("SHOP", 0)]
    public void Validate_ReportsContainerThatIsMainAndFallback(string fallbackName, int expectedErrors)
    {
        // Arrange
        var pair = new MonitorPairConfig { Name = "Shop", Main = Container("shop"), Fallback = Container(fallbackName) };

        // Act
        var errors = Validate(pair);

        // Assert
        Assert.Equal(expectedErrors, errors.Count(e => e.StartsWith("'shop' is used more than once (Pair 'Shop', Main and Pair 'Shop', Fallback).")));
        Assert.Equal(expectedErrors, errors.Count());
    }

    // [I]NVERSE: A service and a container may have the same name, and the same URL may be checked more than once
    [Fact]
    public void Validate_AllowsSameNameForServiceAndContainer_AndSameUrl()
    {
        // Arrange
        var first = new MonitorPairConfig { Name = "Shop", Main = WindowsService("shop"), Fallback = Container("shop") };
        var second = new MonitorPairConfig { Name = "Website", Main = Ping(), Fallback = Ping() };

        // Act & Assert
        Assert.Empty(Validate(first, second));

        static MonitorTargetConfig Ping() => new() { Type = "Ping", HealthCheckUrl = "https://example.com" };
    }

    // [I]NVERSE: Settings that do not belong to the type have no effect, for example after the type was changed
    [Fact]
    public void Validate_IgnoresSettingsOfOtherTypes()
    {
        // Arrange
        var pair = new MonitorPairConfig { Name = "Shop", Main = WindowsService("shop"), Fallback = Container("shop-fallback") };
        pair.Main.ContainerName = "shop-fallback";
        pair.Fallback.ServiceName = "shop";

        // Act & Assert
        Assert.Empty(Validate(pair));
    }

    public static TheoryData<Action<MonitorSettings>, string> InvalidGeneralSettings => new()
    {
        { settings => settings.AlertCooldownMinutes = -1, "AlertCooldownMinutes must be at least 0, not -1." },
        { settings => settings.Smtp.Host = " ", "Smtp: Host is missing." },
        { settings => settings.Smtp.Host = null!, "Smtp: Host is missing." },
        { settings => settings.Smtp.Port = 0, "Smtp: Port must be between 1 and 65535, not 0." },
        { settings => settings.Smtp.Port = 65536, "Smtp: Port must be between 1 and 65535, not 65536." },
        { settings => settings.Smtp.FromEmail = "warden", "Smtp: FromEmail 'warden' is not a valid email address." },
        { settings => settings.Smtp.ToEmail = null!, "Smtp: ToEmail '' is not a valid email address." },
        { settings => settings.Smtp.ToEmail = "a@example.com, b@example.com", "Smtp: ToEmail 'a@example.com, b@example.com' is not a valid email address." },
        { settings => settings.Smtp.ToEmail = "Admin <admin@example.com>", "Smtp: ToEmail 'Admin <admin@example.com>' is not a valid email address." }
    };

    // [E]RROR: Mistakes in the general settings are reported as well. Otherwise, the admin would never get an alert.
    [Theory]
    [MemberData(nameof(InvalidGeneralSettings), DisableDiscoveryEnumeration = true)]
    public void Validate_ReportsMistakeInGeneralSettings(Action<MonitorSettings> change, string expectedError)
    {
        // Arrange
        var settings = new MonitorSettings { MonitorPairs = [CreatePair()] };
        change(settings);

        // Act & Assert
        Assert.Equal([expectedError], Validate(settings));
    }

    // [C]ROSS-CHECK: All mistakes are reported together, so they can be corrected in one go
    [Fact]
    public void Validate_ReportsAllMistakes()
    {
        // Arrange
        var pair = CreatePair();
        pair.FailureThreshold = 0;
        pair.Main.Type = "Dokcer";
        var settings = new MonitorSettings { AlertCooldownMinutes = -1, MonitorPairs = [pair] };

        // Act & Assert
        Assert.Equal(3, Validate(settings).Count());
    }
}
