using Warden.Application.Configuration;
using Warden.Application.Monitoring;
using Warden.Domain.StateMachine;

namespace Warden.Api.Dashboard;

/// <summary>
/// What the dashboard shows about a pair: its settings and its current status.
/// </summary>
/// <param name="Snapshot">Null if the pair is not monitored, for example because its monitoring has failed or has not started yet.</param>
/// <param name="IsBeingRemoved">True while its monitoring is being stopped.</param>
public sealed record PairView(MonitorPairConfig Config, PairSnapshot? Snapshot, bool IsBeingRemoved)
{
    public string Name => Config.Name;

    /// <summary>
    /// Returns true if the last check is overdue. While Warden starts and stops services, a check can take some minutes longer.
    /// </summary>
    public bool IsLate(DateTimeOffset now)
        => Snapshot?.LastCheckedAt is { } checkedAt && now - checkedAt > 2 * TimeSpan.FromSeconds(Config.HealthCheckIntervalSeconds) + TimeSpan.FromMinutes(5);

    /// <summary>
    /// Returns all pairs in the order in which they were added.
    /// </summary>
    public static IReadOnlyList<PairView> GetAll(PairCatalog catalog, PairManager pairManager)
        => [.. catalog.Pairs.Select(pair => Create(pair, catalog, pairManager))];

    /// <summary>
    /// Returns the pair with this name, or null if there is none. Upper and lower case do not matter.
    /// </summary>
    public static PairView? Find(string name, PairCatalog catalog, PairManager pairManager)
        => catalog.Find(name) is { } pair ? Create(pair, catalog, pairManager) : null;

    private static PairView Create(MonitorPairConfig pair, PairCatalog catalog, PairManager pairManager)
        => new(pair, pairManager.Get(pair.Name)?.Snapshot, catalog.IsBeingRemoved(pair.Name));
}
