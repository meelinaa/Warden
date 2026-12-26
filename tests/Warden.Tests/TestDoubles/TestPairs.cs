using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;

namespace Warden.Tests.TestDoubles;

/// <summary>
/// Valid pairs and catalogs for tests.
/// </summary>
public static class TestPairs
{
    /// <summary>
    /// A pair that only checks a URL, so it is valid on every operating system.
    /// </summary>
    public static MonitorPairConfig Ping(string name, int intervalSeconds = 5) => new()
    {
        Name = name,
        Main = new MonitorTargetConfig { Type = "Ping", HealthCheckUrl = $"http://test.local/{Uri.EscapeDataString(name)}" },
        Fallback = new MonitorTargetConfig { Type = "None" },
        HealthCheckIntervalSeconds = intervalSeconds
    };

    /// <summary>
    /// Creates a catalog with these pairs, which have already been saved.
    /// </summary>
    public static async Task<PairCatalog> CreateCatalogAsync(IEnumerable<MonitorPairConfig> pairs, IPairMonitoring? monitoring = null, StatusFeed? feed = null,
        FakePairStore? store = null)
    {
        store ??= new FakePairStore();
        store.Pairs = [.. pairs];
        var catalog = new PairCatalog(store, monitoring ?? new FakePairMonitoring(), Options.Create(new MonitorSettings()),
            new MonitorSettingsValidator(isWindows: true), feed ?? new StatusFeed(), NullLogger<PairCatalog>.Instance);
        await catalog.LoadAsync(CancellationToken.None);
        return catalog;
    }
}
