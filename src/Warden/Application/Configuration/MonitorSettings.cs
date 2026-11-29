namespace Warden.Application.Configuration;

/// <summary>
/// Represents the root configuration object for the monitoring application.
/// Includes SMTP settings for notifications and a list of monitor pairs.
/// </summary>
public class MonitorSettings
{
    public SmtpSettings Smtp { get; set; } = new();
    public List<MonitorPairConfig> MonitorPairs { get; set; } = [];
}
