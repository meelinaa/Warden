namespace Warden.Application.Configuration;

/// <summary>
/// The types of targets that can be used for the main service and the fallback.
/// </summary>
public enum MonitorTargetType
{
    WindowsService,
    Docker,

    /// <summary>
    /// A URL that Warden can check, but neither start nor stop.
    /// </summary>
    Ping,

    /// <summary>
    /// No target. This is only allowed for the fallback.
    /// </summary>
    None,
}
