using MailKit.Net.Smtp;
using Microsoft.Extensions.Options;
using MimeKit;
using Polly;
using Polly.Retry;
using Warden.Application.Configuration;
using Warden.Application.Notifications;

namespace Warden.Infrastructure.Notifications;

/// <summary>
/// Implements IEmailNotifier using MailKit.
/// Connects to an SMTP server (e.g., MailHog) without SSL/TLS for local operation.
/// Includes an automatic retry logic using Polly to handle transient network issues.
/// </summary>
public class SmtpEmailNotifier : IEmailNotifier
{
    private readonly IOptions<MonitorSettings> _options;
    private readonly ILogger<SmtpEmailNotifier> _logger;
    private readonly AsyncRetryPolicy _retryPolicy;
    private readonly Func<MailKit.Net.Smtp.ISmtpClient> _clientFactory;

    /// <summary>
    /// Initializes a new instance of the SmtpEmailNotifier class.
    /// Configures the Polly retry policy for resilient email sending.
    /// </summary>
    /// <param name="clientFactory">Creates the client for each attempt. Only tests need to replace it.</param>
    /// <param name="retryPause">Returns the pause before each retry. Only tests need to replace it.</param>
    public SmtpEmailNotifier(IOptions<MonitorSettings> options, ILogger<SmtpEmailNotifier> logger,
        Func<MailKit.Net.Smtp.ISmtpClient>? clientFactory = null, Func<int, TimeSpan>? retryPause = null)
    {
        _options = options;
        _logger = logger;
        _clientFactory = clientFactory ?? (() => new SmtpClient());
        
        // Retry policy: 3 retries, exponential backoff (2s, 4s, 8s)
        _retryPolicy = Policy
            .Handle<Exception>()
            .WaitAndRetryAsync(
                retryCount: 3,
                sleepDurationProvider: retryPause ?? GetRetryPause,
                onRetry: (exception, timeSpan, retryCount, context) =>
                {
                    _logger.LogWarning(exception, "Email send failed. Retrying ({RetryCount}/3) in {Delay}s...", retryCount, timeSpan.TotalSeconds);
                });
    }

    internal static TimeSpan GetRetryPause(int retry) => TimeSpan.FromSeconds(Math.Pow(2, retry));

    /// <summary>
    /// Asynchronously sends an email alert using the configured SMTP settings.
    /// Retries automatically on failure according to the configured Polly policy.
    /// </summary>
    public async Task SendAlertAsync(string pairName, string subject, string message)
    {
        SmtpSettings smtpConfig = _options.Value.Smtp;

        try
        {
            await _retryPolicy.ExecuteAsync(async () =>
            {
                MimeMessage email = new();
                email.From.Add(new MailboxAddress("Warden Monitor", smtpConfig.FromEmail));
                email.To.Add(new MailboxAddress("Admin", smtpConfig.ToEmail));
                email.Subject = $"[Warden] {pairName}: {subject}";

                email.Body = new TextPart(MimeKit.Text.TextFormat.Plain)
                {
                    Text = message
                };

                using MailKit.Net.Smtp.ISmtpClient client = _clientFactory();
                // Connect without SSL/TLS for local mail server compatibility
                await client.ConnectAsync(smtpConfig.Host, smtpConfig.Port, MailKit.Security.SecureSocketOptions.None);
                await client.SendAsync(email);
                await client.DisconnectAsync(true);
                
                _logger.LogInformation("Email alert sent successfully for pair {PairName}", pairName);
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send email alert for pair {PairName} after 3 retries", pairName);
        }
    }
}
