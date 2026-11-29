namespace Warden.Application.Configuration;

/// <summary>
/// Represents the configuration for a specific monitor target (main or fallback).
/// Defines the type of target (e.g., WindowsService, Docker) and necessary connection details.
/// </summary>
public class MonitorTargetConfig
{
    /// <summary>
    /// The name of a <see cref="MonitorTargetType"/>. Upper and lower case do not matter.
    /// This is a string, so the check at the start can report a wrong type together with all other mistakes.
    /// </summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>
    /// Required for the type WindowsService.
    /// </summary>
    public string ServiceName { get; set; } = string.Empty;

    /// <summary>
    /// Required for the type Docker.
    /// </summary>
    public string? ContainerName { get; set; }

    /// <summary>
    /// Required for the type Ping. For WindowsService and Docker, this is an optional additional check.
    /// </summary>
    public string? HealthCheckUrl { get; set; }

    /// <summary>
    /// Returns the type of the target, or null if it is unknown. Unlike Enum.TryParse, this does not accept numbers.
    /// </summary>
    public MonitorTargetType? GetTargetType()
        => Enum.GetNames<MonitorTargetType>().FirstOrDefault(name => name.Equals(Type, StringComparison.OrdinalIgnoreCase)) is { } name
            ? Enum.Parse<MonitorTargetType>(name)
            : null;
}
