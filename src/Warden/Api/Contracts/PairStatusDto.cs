namespace Warden.Api.Contracts;

/// <summary>
/// Data Transfer Object that represents the current runtime status of a monitored pair.
/// Returned by the status API so that Swagger/OpenAPI can generate a typed schema.
/// </summary>
/// <param name="PairName">The unique name of the monitor pair.</param>
/// <param name="State">The current state of the state machine (e.g. Healthy, FallbackActive).</param>
/// <param name="StateChangedAt">Since when the pair has been in this state (UTC).</param>
/// <param name="LastMainHealth">The last observed health status of the main target. Null before the first check.</param>
/// <param name="LastFallbackHealth">The last observed health status of the fallback target. Null before the first check, or if there is no fallback.</param>
/// <param name="LastCheckedAt">When both targets were last checked (UTC). Null before the first check.</param>
public sealed record PairStatusDto(
    string PairName,
    string State,
    DateTimeOffset StateChangedAt,
    string? LastMainHealth,
    string? LastFallbackHealth,
    DateTimeOffset? LastCheckedAt);
