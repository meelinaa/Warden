using System.Text.Json;
using Warden.Application.Configuration;
using Warden.Infrastructure.Storage;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Infrastructure.Storage;

public sealed class PairFileTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("warden-test-").FullName;
    private readonly string _path;
    private readonly PairFile _sut;

    public PairFileTests()
    {
        _path = Path.Combine(_folder, "data", "pairs.json"); // The folder does not exist yet.
        _sut = new PairFile(_path);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // [B]OUNDARY: Before the first change, nothing has been saved
    [Fact]
    public async Task LoadAsync_ReturnsNull_WithoutFile()
    {
        // Act & Assert
        Assert.Null(await _sut.LoadAsync(CancellationToken.None));
    }

    // [R]IGHT: The pairs are saved with all their settings, and the folder is created
    [Fact]
    public async Task SaveAsync_ThenLoadAsync_KeepsAllSettings()
    {
        // Arrange
        var docker = new MonitorPairConfig
        {
            Name = "Shop",
            Main = new MonitorTargetConfig { Type = "Docker", ContainerName = "shop-main", HealthCheckUrl = "http://localhost:8080/health" },
            Fallback = new MonitorTargetConfig { Type = "Docker", ContainerName = "shop-fallback" },
            HealthCheckIntervalSeconds = 2,
            FailureThreshold = 4,
            RecoveryThreshold = 5,
            PendingTimeoutSeconds = 90,
            AutomaticRecovery = false,
            RecoveryDelaySeconds = 120,
            SendEmails = false,
            EmailRecipients = ["ops@example.com", "dev@example.com"],
            EmailRecipientField = EmailRecipientField.Bcc
        };

        // Act
        await _sut.SaveAsync([docker, TestPairs.Ping("Größe")]);
        var loaded = await _sut.LoadAsync(CancellationToken.None);

        // Assert
        Assert.Equal(JsonSerializer.Serialize<IEnumerable<MonitorPairConfig>>([docker, TestPairs.Ping("Größe")]), JsonSerializer.Serialize(loaded));
        Assert.Equal(_path, _sut.Location);
    }

    // [R]IGHT: The file looks like MonitorPairs in appsettings.json, so people can read it and copy pairs
    [Fact]
    public async Task SaveAsync_WritesFormatOfSettings()
    {
        // Act
        await _sut.SaveAsync([TestPairs.Ping("Größe")]);

        // Assert
        var content = await File.ReadAllTextAsync(_path);
        Assert.StartsWith("{\n  \"MonitorPairs\": [\n    {\n      \"Name\": \"Größe\",", content.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("ContainerName", content); // Settings without a value are left out.
        Assert.Contains("\"EmailRecipientField\": \"To\"", content); // A word, not a number, as in appsettings.json
    }

    // [C]ROSS-CHECK: A file from a version without emails per pair is still readable. Its pairs send their alerts to Smtp:ToEmail.
    [Fact]
    public async Task LoadAsync_UsesDefaultEmails_ForOldFile()
    {
        // Arrange
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        await File.WriteAllTextAsync(_path, """{"MonitorPairs":[{"Name":"Shop","Main":{"Type":"Ping","HealthCheckUrl":"http://shop"},"Fallback":{"Type":"None"}}]}""");

        // Act
        var pair = Assert.Single((await _sut.LoadAsync(CancellationToken.None))!);

        // Assert
        Assert.True(pair.SendEmails);
        Assert.Empty(pair.EmailRecipients);
        Assert.Equal(EmailRecipientField.To, pair.EmailRecipientField);
    }

    // [R]IGHT: A file that was written by hand may differ in upper and lower case, like appsettings.json
    [Fact]
    public async Task LoadAsync_IgnoresCaseOfSettings()
    {
        // Arrange
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        await File.WriteAllTextAsync(_path, """{ "monitorPairs": [ { "name": "Shop", "main": { "type": "Ping", "healthCheckUrl": "http://x" }, "fallback": { "type": "None" }, "emailRecipientField": "bcc" } ] }""");

        // Act
        var loaded = await _sut.LoadAsync(CancellationToken.None);

        // Assert
        var pair = Assert.Single(loaded!);
        Assert.Equal(("Shop", "Ping", "http://x", "None"), (pair.Name, pair.Main.Type, pair.Main.HealthCheckUrl, pair.Fallback.Type));
        Assert.Equal(EmailRecipientField.Bcc, pair.EmailRecipientField);
    }

    // [E]RROR: A misspelled setting would have no effect, and a missing pair would not be monitored. Both are errors instead.
    [Theory]
    [InlineData("""{ "MonitorPairs": [ { "Name": "Shop", "FailureTreshold": 5 } ] }""")]
    [InlineData("""{ "MonitorPairs": [ null ] }""")]
    [InlineData("""{ "Pairs": [] }""")]
    [InlineData("null")]
    [InlineData("{ \"MonitorPairs\": [")]
    [InlineData("""{ "MonitorPairs": [ { "Name": "Shop", "EmailRecipientField": "Cc" } ] }""")]
    [InlineData("""{ "MonitorPairs": [ { "Name": "Shop", "EmailRecipientField": 1 } ] }""")]
    public async Task LoadAsync_Throws_WhenFileIsDamaged(string content)
    {
        // Arrange
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        await File.WriteAllTextAsync(_path, content);

        // Act & Assert
        await Assert.ThrowsAsync<JsonException>(() => _sut.LoadAsync(CancellationToken.None));
    }
}
