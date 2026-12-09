using MailKit.Net.Smtp;
using MimeKit;

namespace Warden.Infrastructure.Notifications;

/// <summary>
/// Sends an email to all recipients that the mail server accepts. Normally, MailKit sends nothing if the server rejects a single address,
/// so a mistake in one address of a pair would stop its alerts for everybody. A temporary answer still stops the email, because it is sent
/// again later. Otherwise, the recipient with this answer would never get it.
/// </summary>
/// <param name="onRejected">Is called for every address that the mail server finally rejects (5xx).</param>
public sealed class TolerantSmtpClient(Action<MimeMessage, MailboxAddress, SmtpResponse> onRejected) : SmtpClient
{
    /// <inheritdoc/>
    /// <remarks>Only a final rejection (5xx) lets the email go to the other recipients. A temporary one (4xx), for example because of
    /// greylisting, throws like before, so the whole email is sent again later.</remarks>
    protected override void OnRecipientNotAccepted(MimeMessage message, MailboxAddress mailbox, SmtpResponse response)
    {
        if ((int)response.StatusCode < 500)
            base.OnRecipientNotAccepted(message, mailbox, response);

        onRejected(message, mailbox, response);
    }

    /// <inheritdoc/>
    /// <remarks>MailKit would report this as a rejected email, which is never sent again. All addresses of a pair may be wrong, but they can be
    /// corrected in the dashboard. The email is therefore sent again later, like when the mail server is down.</remarks>
    protected override void OnNoRecipientsAccepted(MimeMessage message)
        => throw new SmtpCommandException(SmtpErrorCode.RecipientNotAccepted, SmtpStatusCode.MailboxUnavailable, "The mail server has rejected all recipients.");
}
