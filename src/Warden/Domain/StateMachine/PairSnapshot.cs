using Warden.Domain.Monitoring;

namespace Warden.Domain.StateMachine;

/// <summary>
/// The status of a pair at one point in time. It never changes, so its values always belong together.
/// </summary>
/// <param name="MainHealth">Null before the first check.</param>
/// <param name="FallbackHealth">Null before the first check.</param>
public sealed record PairSnapshot(PairState State, HealthStatus? MainHealth, HealthStatus? FallbackHealth);
