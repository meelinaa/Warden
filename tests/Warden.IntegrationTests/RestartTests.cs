using System.Collections.Concurrent;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Warden.Api.Contracts;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;
using Warden.Application.Notifications;
using Warden.Domain.Monitoring;

namespace Warden.IntegrationTests;

/// <summary>
/// Starts Warden several times with the same files, like after a restart. Its services and emails are not real.
/// </summary>
public sealed class RestartTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("warden-test-").FullName;
    private readonly Target _main = new() { IsRunning = false };
    private readonly Target _fallback = new();
    private readonly EmailRecorder _emails = new();

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private WebApplicationFactory<Program> CreateFactory()
        => new WardenApplicationFactory { DataFolder = _folder }.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<MonitorSettings>(settings => settings.MonitorPairs.Add(new MonitorPairConfig
            {
                Name = "Shop",
                Main = new MonitorTargetConfig { Type = "Docker", ContainerName = "main" },
                Fallback = new MonitorTargetConfig { Type = "Docker", ContainerName = "fallback" },
                HealthCheckIntervalSeconds = 1,
                FailureThreshold = 1,
                RecoveryThreshold = 1,
                AutomaticRecovery = false
            }));
            services.AddSingleton<IMonitorTargetFactory>(new TargetFactory(_main, _fallback));
            services.AddSingleton(new EmailStatus(_emails));
        }));

    private static async Task<PairStatusDto> WaitForStateAsync(HttpClient client, string state)
    {
        for (var i = 0; i < 200; i++)
        {
            var pair = (await client.GetFromJsonAsync<List<PairStatusDto>>("/api/v1/pairs"))!.SingleOrDefault();
            if (pair?.State == state && pair.LastCheckedAt is not null)
                return pair;

            await Task.Delay(50);
        }

        throw new TimeoutException($"The pair did not reach the state {state}.");
    }

    private static async Task<string[]> GetHistoryAsync(HttpClient client)
        => [.. (await client.GetFromJsonAsync<List<StateChangeDto>>("/api/v1/pairs/Shop/history"))!.Select(change => $"{change.From} -> {change.To}")];

    // [R]IGHT: The history and the state of an outage are kept after a restart. Every alert is only sent once. The history shows
    // the time without monitoring as Startup.
    [Fact]
    public async Task Warden_ContinuesOutage_AfterRestart()
    {
        // Arrange: The first start, with an outage
        PairStatusDto before;
        await using (var factory = CreateFactory())
        {
            using var client = factory.CreateClient();
            before = await WaitForStateAsync(client, "FallbackActive");
        }

        // Act & Assert: The outage goes on. Meanwhile, the main service is repaired.
        await using (var factory = CreateFactory())
        {
            using var client = factory.CreateClient();
            var after = await WaitForStateAsync(client, "FallbackActive");
            Assert.Equal(before.StateChangedAt, after.StateChangedAt);
            Assert.Equal(["Startup -> FallbackActive", "FallbackActive -> Startup", "Degraded -> FallbackActive", "Startup -> Degraded"], await GetHistoryAsync(client));
            Assert.Equal(["MAIN SERVICE CRASHED"], _emails.Subjects);

            _main.IsRunning = true;
            await WaitForStateAsync(client, "Healthy");
        }

        Assert.Equal(["MAIN SERVICE CRASHED", "SERVICE RECOVERED"], _emails.Subjects);
        Assert.Equal((true, false), (_main.IsRunning, _fallback.IsRunning));

        // The third start also knows everything that was saved while Warden was being stopped.
        await using (var factory = CreateFactory())
        {
            using var client = factory.CreateClient();
            await WaitForStateAsync(client, "Healthy");
            Assert.Equal(
                [
                    "Startup -> Healthy", "Healthy -> Startup", "Recovering -> Healthy", "FallbackActive -> Recovering",
                    "Startup -> FallbackActive", "FallbackActive -> Startup", "Degraded -> FallbackActive", "Startup -> Degraded"
                ],
                await GetHistoryAsync(client));
        }

        Assert.Equal(2, _emails.Subjects.Count);
    }

    // [E]RROR: Damaged files do not prevent the monitoring. Warden then begins from the start and reports the outage again.
    [Fact]
    public async Task Warden_Starts_WithDamagedFiles()
    {
        // Arrange
        File.WriteAllText(Path.Combine(_folder, "checkpoint.json"), "{");
        File.WriteAllText(Path.Combine(_folder, "history.jsonl"), "no JSON\n");

        // Act
        string[] history;
        await using (var factory = CreateFactory())
        {
            using var client = factory.CreateClient();
            await WaitForStateAsync(client, "FallbackActive");
            history = await GetHistoryAsync(client);
        }

        // Assert
        Assert.Equal(["Degraded -> FallbackActive", "Startup -> Degraded"], history);
        Assert.Equal(["MAIN SERVICE CRASHED"], _emails.Subjects);
        Assert.Equal(4, File.ReadAllLines(Path.Combine(_folder, "history.jsonl")).Length); // The damaged line, both changes and the stop
        Assert.Equal("{", File.ReadAllText(Path.Combine(_folder, "checkpoint.damaged.json"))); // It may contain unsent emails.
        Assert.Contains("\"state\":\"FallbackActive\"", File.ReadAllText(Path.Combine(_folder, "checkpoint.json")));
    }

    private sealed class Target : IMonitorTarget
    {
        public volatile bool IsRunning;

        public Task StartAsync(CancellationToken ct = default)
        {
            IsRunning = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct = default)
        {
            IsRunning = false;
            return Task.CompletedTask;
        }

        public Task<HealthStatus> CheckHealthAsync(CancellationToken ct = default)
            => Task.FromResult(IsRunning ? HealthStatus.Running : HealthStatus.Stopped);
    }

    private sealed class TargetFactory(Target main, Target fallback) : IMonitorTargetFactory
    {
        public IMonitorTarget Create(MonitorTargetConfig config) => config.ContainerName == "main" ? main : fallback;
    }

    private sealed class EmailRecorder : IEmailNotifier
    {
        public ConcurrentQueue<string> Subjects { get; } = [];

        public Task SendAlertAsync(string pairName, string subject, string message, IReadOnlyList<string> recipients, EmailRecipientField field)
        {
            Subjects.Enqueue(subject);
            return Task.CompletedTask;
        }

        public Task CheckConnectionAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
