using System.Runtime.CompilerServices;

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

    /// <summary>
    /// Returns the target with the settings of its type. Normally, this always works, because the settings are checked when Warden starts.
    /// </summary>
    /// <exception cref="ArgumentException">A required setting is missing.</exception>
    /// <exception cref="NotSupportedException">The type is unknown.</exception>
    public TargetDefinition ToDefinition()
    {
        return GetTargetType() switch
        {
            MonitorTargetType.WindowsService => new WindowsServiceTarget(Require(ServiceName), HealthCheckUrl),
            MonitorTargetType.Docker => new DockerTarget(Require(ContainerName), HealthCheckUrl),
            MonitorTargetType.Ping => new PingTarget(Require(HealthCheckUrl)),
            MonitorTargetType.None => new NoTarget(),
            _ => throw new NotSupportedException($"Target type '{Type}' is not supported.")
        };

        string Require(string? value, [CallerArgumentExpression(nameof(value))] string setting = "")
            => string.IsNullOrWhiteSpace(value) ? throw new ArgumentException($"{setting} is required for the type {Type}.") : value;
    }
}
