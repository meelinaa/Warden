namespace Warden.Application.Configuration;

/// <summary>
/// A URL that Warden can check, but neither start nor stop.
/// </summary>
public sealed record PingTarget(string HealthCheckUrl);
