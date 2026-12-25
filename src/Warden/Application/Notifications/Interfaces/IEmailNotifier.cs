using Warden.Application.Configuration;

namespace Warden.Application.Notifications;

/// <summary>
/// Defines the interface for sending email notifications.
/// Used to decouple the notification mechanism from the monitoring logic.
/// </summary>
public interface IEmailNotifier
{
    /// <summary>
    /// Asynchronously sends an email alert.
    /// Used to notify administrators when a service state changes critically. It cannot be cancelled, because Warden still sends
    /// its last emails while it is being stopped. <see cref="PairAlerts.FlushAsync"/> limits how long this may take.
    /// </summary>
    /// <param name="recipients">Who receives the email. Empty: Smtp:ToEmail.</param>
    /// <param name="field">Whether the recipients see each other.</param>
    /// <exception cref="EmailRejectedException">The email will never be accepted, so sending it again would not help.</exception>
    /// <exception cref="Exception">The email could not be sent. It may be possible later.</exception>
    Task SendAlertAsync(string pairName, string subject, string message, IReadOnlyList<string> recipients, EmailRecipientField field);

    /// <summary>
    /// Connects to the mail server and logs in if this is configured, but sends no email.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled because Warden is stopping.</exception>
    /// <exception cref="Exception">The mail server cannot be used.</exception>
    Task CheckConnectionAsync(CancellationToken ct);
}
