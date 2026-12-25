namespace Warden.Application.Notifications;

/// <summary>
/// The mail server has finally rejected this email, for example as spam. Sending it again would not help.
/// </summary>
public class EmailRejectedException(string message, Exception innerException) : Exception(message, innerException);
