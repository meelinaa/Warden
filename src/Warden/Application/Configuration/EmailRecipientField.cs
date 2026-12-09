namespace Warden.Application.Configuration;

/// <summary>
/// Where the recipients of the emails of a pair are written in the email.
/// </summary>
public enum EmailRecipientField
{
    /// <summary>
    /// Every recipient sees the addresses of the others.
    /// </summary>
    To,

    /// <summary>
    /// No recipient sees the addresses of the others. The email then says "undisclosed-recipients" in To.
    /// </summary>
    Bcc,
}
