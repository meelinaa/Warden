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
    /// <exception cref="EmailRejectedException">The email will never be accepted, so sending it again would not help.</exception>
    /// <exception cref="Exception">The email could not be sent. It may be possible later.</exception>
    Task SendAlertAsync(string pairName, string subject, string message);
}
