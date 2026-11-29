namespace Warden.Api.Contracts;

/// <summary>
/// Data Transfer Object that represents the current runtime status of a monitored pair.
/// Returned by the status API so that Swagger/OpenAPI can generate a typed schema.
/// </summary>
public sealed record PairStatusDto(
    /// <summary>The unique name of the monitor pair.</summary>
    string PairName,

    /// <summary>The current state of the state machine (e.g. Healthy, FallbackActive).</summary>
    string State,

    /// <summary>Since when the pair has been in this state (UTC).</summary>
    DateTimeOffset StateChangedAt,

    /// <summary>The last observed health status of the main target. Null before the first check.</summary>
    string? LastMainHealth,

    /// <summary>The last observed health status of the fallback target. Null before the first check, or if there is no fallback.</summary>
    string? LastFallbackHealth,

    /// <summary>When both targets were last checked (UTC). Null before the first check.</summary>
    DateTimeOffset? LastCheckedAt
);
