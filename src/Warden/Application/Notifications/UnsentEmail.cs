namespace Warden.Application.Notifications;

/// <summary>
/// An email that has not been sent yet. It is saved, so a restart of Warden cannot lose it.
/// </summary>
/// <param name="CreatedAt">Warden tries to send it for 24 hours from this time on.</param>
public sealed record UnsentEmail(string Subject, string Text, DateTimeOffset CreatedAt);
