using Microsoft.Extensions.DependencyInjection;
using Warden.Application.Monitoring;
using Warden.Domain.StateMachine;
using Warden.Infrastructure.Monitoring.Targets;

namespace Warden.IntegrationTests;

public class StatusApiTests
{
    // [C]ROSS-CHECK: The names and formats of the values must not change, because other programs use them.
    // This is also the format in the README.
    [Theory]
    [InlineData("/api/v1/pairs", "[", "]")]
    [InlineData("/api/v1/pairs/Shop", "", "")]
    public async Task Get_ReturnsDocumentedJson(string path, string prefix, string suffix)
    {
        // Arrange
        using var factory = new WardenApplicationFactory();
        using var client = factory.CreateClient();
        var time = new FixedTimeProvider(new DateTimeOffset(2026, 11, 29, 18, 30, 5, TimeSpan.Zero));
        var machine = new PairStateMachine("Shop", new NoOpMonitor(), new NoOpMonitor(), PairPolicy.Default, time);
        factory.Services.GetRequiredService<PairManager>().Register("Shop", machine);

        // Act
        var before = await client.GetStringAsync(path);
        await machine.TickAsync(CancellationToken.None);
        var after = await client.GetStringAsync(path);

        // Assert
        Assert.Equal(
            prefix + "{\"pairName\":\"Shop\",\"state\":\"Startup\",\"stateChangedAt\":\"2026-11-29T18:30:05+00:00\","
                + "\"lastMainHealth\":null,\"lastFallbackHealth\":null,\"lastCheckedAt\":null}" + suffix,
            before);
        Assert.Equal(
            prefix + "{\"pairName\":\"Shop\",\"state\":\"Healthy\",\"stateChangedAt\":\"2026-11-29T18:30:05+00:00\","
                + "\"lastMainHealth\":\"Running\",\"lastFallbackHealth\":null,\"lastCheckedAt\":\"2026-11-29T18:30:05+00:00\"}" + suffix,
            after);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
