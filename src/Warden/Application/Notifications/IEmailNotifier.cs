namespace Warden.Application.Notifications;

/// <summary>
/// Defines the interface for sending email notifications.
/// Used to decouple the notification mechanism from the monitoring logic.
/// </summary>
public interface IEmailNotifier
{
    /// <summary>
    /// Asynchronously sends an email alert.
    /// Used to notify administrators when a service state changes critically.
    /// </summary>
    /// <exception cref="Exception">The email could not be sent.</exception>
    Task SendAlertAsync(string pairName, string subject, string message);
}
