using Warden.Application.Configuration;
using Warden.Application.Notifications;

namespace Warden.IntegrationTests;

/// <summary>
/// Never contacts a mail server. With an error, it behaves as if the mail server could not be used.
/// </summary>
public sealed class FakeEmailNotifier(Exception? error = null) : IEmailNotifier
{
    public Task SendAlertAsync(string pairName, string subject, string message, IReadOnlyList<string> recipients, EmailRecipientField field)
        => UseMailServerAsync();

    public Task CheckConnectionAsync(CancellationToken ct) => UseMailServerAsync();

    private Task UseMailServerAsync() => error is null ? Task.CompletedTask : Task.FromException(error);
}
