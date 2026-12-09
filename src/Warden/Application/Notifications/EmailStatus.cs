using Warden.Application.Configuration;

namespace Warden.Application.Notifications;

/// <summary>
/// Passes everything on to the real notifier and remembers whether the mail server could be used the last time.
/// </summary>
public class EmailStatus(IEmailNotifier notifier) : IEmailNotifier
{
    private volatile string? _problem;

    /// <summary>
    /// Why no emails can be sent. Null if no problem is known.
    /// </summary>
    public string? Problem => _problem;

    /// <inheritdoc/>
    public Task SendAlertAsync(string pairName, string subject, string message, IReadOnlyList<string> recipients, EmailRecipientField field)
        => RememberResultAsync(() => notifier.SendAlertAsync(pairName, subject, message, recipients, field));

    /// <inheritdoc/>
    public Task CheckConnectionAsync(CancellationToken ct) => RememberResultAsync(() => notifier.CheckConnectionAsync(ct));

    private async Task RememberResultAsync(Func<Task> useMailServer)
    {
        try
        {
            await useMailServer();
            _problem = null;
        }
        catch (EmailRejectedException)
        {
            _problem = null; // The mail server works, it only does not accept this email.
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) // Otherwise, Warden is stopping.
        {
            _problem = ex.Message;
            throw;
        }
    }
}
