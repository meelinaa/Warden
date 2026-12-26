namespace Warden.Application.Configuration;

/// <summary>
/// Represents the root configuration object for the monitoring application.
/// Includes SMTP settings for notifications and a list of monitor pairs.
/// </summary>
public class MonitorSettings
{
    /// <summary>
    /// If an alert of a pair is repeated more than three times within this time, further ones are sent together.
    /// With 0, every alert is sent at once.
    /// </summary>
    public int AlertCooldownMinutes { get; set; } = 10;

    public SmtpSettings Smtp { get; set; } = new();
    public List<MonitorPairConfig> MonitorPairs { get; set; } = [];
}
