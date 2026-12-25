namespace Warden.Application.Configuration;

/// <summary>
/// How the connection to the mail server is encrypted.
/// </summary>
public enum SmtpSecurity
{
    /// <summary>
    /// Encrypted if the server supports it, and always on port 465.
    /// </summary>
    Auto,

    /// <summary>
    /// Always encrypted. The connection begins without encryption and changes to it at once, usually on port 587.
    /// </summary>
    StartTls,

    /// <summary>
    /// Always encrypted from the beginning, usually on port 465.
    /// </summary>
    SslOnConnect,

    /// <summary>
    /// Never encrypted. Only for a mail server on the same computer.
    /// </summary>
    None,
}
