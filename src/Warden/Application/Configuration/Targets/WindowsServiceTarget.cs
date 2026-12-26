namespace Warden.Application.Configuration;

/// <param name="HealthCheckUrl">An additional check, or null if there is none.</param>
public sealed record WindowsServiceTarget(string ServiceName, string? HealthCheckUrl);
