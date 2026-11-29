namespace Warden.Application.Configuration;

/// <summary>
/// Represents the configuration for a specific monitor target (main or fallback).
/// Defines the type of target (e.g., WindowsService, DockerContainer) and necessary connection details.
/// </summary>
public class MonitorTargetConfig
{
    /// <summary>
    /// The type of the monitor target. Valid values contains: "Windows", "Docker", "Ping", "None".
    /// </summary>
    public string Type { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;
    public string? ContainerName { get; set; }
    public string? HealthCheckUrl { get; set; }
}
