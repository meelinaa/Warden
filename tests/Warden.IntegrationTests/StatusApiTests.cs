using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Warden.Application.Monitoring;
using Warden.Application.Storage;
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

    // [C]ROSS-CHECK: The same applies to the history
    [Fact]
    public async Task GetHistory_ReturnsDocumentedJson()
    {
        // Arrange
        using var factory = new WardenApplicationFactory();
        using var client = factory.CreateClient();
        factory.Services.GetRequiredService<PairManager>().Register("Shop", new PairStateMachine("Shop", new NoOpMonitor(), new NoOpMonitor()));
        factory.Services.GetRequiredService<PairHistory>().Add(new HistoryEntry("Shop", new DateTimeOffset(2026, 11, 30, 18, 30, 5, TimeSpan.Zero),
            PairState.Degraded, PairState.FallbackActive, "The main service failed 3 checks in a row (status: Crashed)."));

        // Act
        var json = await client.GetStringAsync("/api/v1/pairs/Shop/history");

        // Assert
        Assert.Equal(
            "[{\"time\":\"2026-11-30T18:30:05+00:00\",\"from\":\"Degraded\",\"to\":\"FallbackActive\","
                + "\"reason\":\"The main service failed 3 checks in a row (status: Crashed).\"}]",
            json);
    }

    // [B]OUNDARY: Between 1 and 1000 changes can be requested. By default, there are 100.
    [Theory]
    [InlineData("", HttpStatusCode.OK, 100)]
    [InlineData("?limit=1", HttpStatusCode.OK, 1)]
    [InlineData("?limit=1000", HttpStatusCode.OK, 1000)]
    [InlineData("?limit=0", HttpStatusCode.BadRequest, null)]
    [InlineData("?limit=1001", HttpStatusCode.BadRequest, null)]
    [InlineData("?limit=all", HttpStatusCode.BadRequest, null)]
    public async Task GetHistory_LimitsNumberOfChanges(string query, HttpStatusCode expectedStatus, int? expectedCount)
    {
        // Arrange
        using var factory = new WardenApplicationFactory();
        using var client = factory.CreateClient();
        factory.Services.GetRequiredService<PairManager>().Register("Shop", new PairStateMachine("Shop", new NoOpMonitor(), new NoOpMonitor()));
        var history = factory.Services.GetRequiredService<PairHistory>();
        for (var i = 0; i < 1100; i++)
            history.Add(new HistoryEntry("Shop", DateTimeOffset.UnixEpoch, PairState.Healthy, PairState.Degraded, ""));

        // Act
        var response = await client.GetAsync($"/api/v1/pairs/Shop/history{query}");

        // Assert
        Assert.Equal(expectedStatus, response.StatusCode);
        if (expectedCount is not null)
            Assert.Equal(expectedCount, (await response.Content.ReadFromJsonAsync<List<object>>())!.Count);
    }

    // [B]OUNDARY: Unknown pairs are answered with 404
    [Fact]
    public async Task GetHistory_ReturnsNotFound_WhenPairDoesNotExist()
    {
        // Arrange
        using var factory = new WardenApplicationFactory();
        using var client = factory.CreateClient();

        // Act
        var response = await client.GetAsync("/api/v1/pairs/UnknownPair/history");

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
