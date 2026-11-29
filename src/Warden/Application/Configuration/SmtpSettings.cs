namespace Warden.Application.Configuration;

/// <summary>
/// Represents the SMTP server configuration for sending email notifications.
/// Defines host, port, and email addresses.
/// </summary>
public class SmtpSettings
{
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 1025;
    public string FromEmail { get; set; } = "warden@local";
    public string ToEmail { get; set; } = "admin@local";
}
