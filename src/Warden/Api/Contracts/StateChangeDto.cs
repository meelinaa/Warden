namespace Warden.Api.Contracts;

/// <summary>
/// Data Transfer Object that represents a change of a pair's state.
/// </summary>
/// <param name="Time">When the state has changed (UTC).</param>
/// <param name="From">The previous state (e.g. Degraded).</param>
/// <param name="To">The new state (e.g. FallbackActive).</param>
/// <param name="Reason">Why the state has changed.</param>
public sealed record StateChangeDto(DateTimeOffset Time, string From, string To, string Reason);
