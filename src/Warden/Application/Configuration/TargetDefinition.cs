namespace Warden.Application.Configuration;

/// <summary>
/// A target that only has the settings of its type. Unlike <see cref="MonitorTargetConfig"/>, it cannot be incomplete.
/// For example, there is no container without a name. The compiler also warns about every switch expression that forgets a type.
/// </summary>
public union TargetDefinition(WindowsServiceTarget, DockerTarget, PingTarget, NoTarget);

/// <param name="HealthCheckUrl">An additional check, or null if there is none.</param>
public sealed record WindowsServiceTarget(string ServiceName, string? HealthCheckUrl);

/// <param name="HealthCheckUrl">An additional check, or null if there is none.</param>
public sealed record DockerTarget(string ContainerName, string? HealthCheckUrl);

/// <summary>
/// A URL that Warden can check, but neither start nor stop.
/// </summary>
public sealed record PingTarget(string HealthCheckUrl);

/// <summary>
/// There is no fallback.
/// </summary>
public sealed record NoTarget;
