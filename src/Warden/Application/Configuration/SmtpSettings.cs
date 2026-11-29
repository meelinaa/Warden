namespace Warden.Application.Configuration;

/// <summary>
/// Represents the SMTP server configuration for sending email notifications.
/// Defines host, port, email addresses, encryption and login.
/// </summary>
public class SmtpSettings
{
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 1025;
    public string FromEmail { get; set; } = "warden@local";
    public string ToEmail { get; set; } = "admin@local";
    public SmtpSecurity Security { get; set; } = SmtpSecurity.Auto;

    /// <summary>
    /// User name for the login. Empty if the mail server needs no login.
    /// </summary>
    public string? Username { get; set; }

    /// <summary>
    /// Password for the login. It must not be in appsettings.json, because that file is in the repository.
    /// </summary>
    public string? Password { get; set; }
}
