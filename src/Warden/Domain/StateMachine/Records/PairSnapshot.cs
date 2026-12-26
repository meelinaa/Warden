using Warden.Domain.Monitoring;

namespace Warden.Domain.StateMachine;

/// <summary>
/// The status of a pair at one point in time. It never changes, so its values always belong together.
/// </summary>
/// <param name="StateChangedAt">Since when the pair has been in this state.</param>
/// <param name="MainHealth">Null before the first check.</param>
/// <param name="FallbackHealth">Null before the first check, or if there is no fallback.</param>
/// <param name="LastCheckedAt">When both targets were last checked. Null before the first check.</param>
public sealed record PairSnapshot(
    PairState State,
    DateTimeOffset StateChangedAt,
    HealthStatus? MainHealth,
    HealthStatus? FallbackHealth,
    DateTimeOffset? LastCheckedAt);
