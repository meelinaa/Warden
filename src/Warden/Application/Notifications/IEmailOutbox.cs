namespace Warden.Application.Notifications;

/// <summary>
/// Keeps all emails that have not been sent yet, together with the state that belongs to them (outbox pattern).
/// After a restart of Warden, none of them is missing.
/// </summary>
public interface IEmailOutbox
{
    /// <summary>
    /// Replaces the unsent emails of a pair. This does not save them yet, so it never waits for the disk.
    /// </summary>
    void Update(string pairName, IReadOnlyList<UnsentEmail> unsentEmails);

    /// <summary>
    /// Saves everything. This has to happen before an email is sent. Otherwise, the saved state could be older than what
    /// the admin knows. After "SERVICE RECOVERED", for example, it would still contain the outage. If Warden then crashed
    /// and the service failed again, Warden would continue the old outage and would not report the new one.
    /// </summary>
    Task SaveBeforeSendingAsync();
}
