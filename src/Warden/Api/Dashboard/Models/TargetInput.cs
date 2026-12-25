using Warden.Application.Configuration;

namespace Warden.Api.Dashboard;

/// <summary>
/// What is entered in the dashboard for the main service or the fallback.
/// </summary>
public sealed class TargetInput
{
    /// <summary>
    /// Windows services are only available on Windows.
    /// </summary>
    public static readonly string DefaultType = OperatingSystem.IsWindows() ? nameof(MonitorTargetType.WindowsService) : nameof(MonitorTargetType.Docker);

    /// <summary>
    /// The name of a <see cref="MonitorTargetType"/>.
    /// </summary>
    public string Type { get; set; } = "";

    /// <summary>
    /// The name of the Windows service or the container, depending on the type.
    /// </summary>
    public string Name { get; set; } = "";

    public string HealthCheckUrl { get; set; } = "";

    /// <summary>
    /// Returns the target. Only the settings of its type are kept, so a name that was entered for another type is not saved.
    /// </summary>
    public MonitorTargetConfig ToConfig()
    {
        MonitorTargetType? type = new MonitorTargetConfig { Type = Type }.GetTargetType();
        return new MonitorTargetConfig
        {
            Type = Type,
            ServiceName = type == MonitorTargetType.WindowsService ? Name.Trim() : "",
            ContainerName = type == MonitorTargetType.Docker ? Name.Trim() : null,
            HealthCheckUrl = type != MonitorTargetType.None && !string.IsNullOrWhiteSpace(HealthCheckUrl) ? HealthCheckUrl.Trim() : null
        };
    }
}
