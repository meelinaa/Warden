namespace Warden.Application.Configuration;

/// <param name="HealthCheckUrl">An additional check, or null if there is none.</param>
public sealed record DockerTarget(string ContainerName, string? HealthCheckUrl);
