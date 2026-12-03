using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;
using Polly;
using Polly.Retry;
using Warden.Application.Configuration;
using Warden.Application.Notifications;

namespace Warden.Infrastructure.Notifications;

/// <summary>
/// Implements IEmailNotifier using MailKit.
/// Connects to an SMTP server, with encryption and a login if this is configured.
/// Includes an automatic retry logic using Polly to handle transient network issues.
/// </summary>
public class SmtpEmailNotifier : IEmailNotifier
{
    /// <summary>
    /// How long an attempt may take. Otherwise, a mail server that does not answer could block all further alerts.
    /// </summary>
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How often an attempt is repeated. The pauses before the retries take 2, 4 and 8 seconds.
    /// </summary>
    private const int MaxRetries = 3;

    private readonly IOptions<MonitorSettings> _options;
    private readonly ILogger<SmtpEmailNotifier> _logger;
    private readonly ResiliencePipeline _retries;
    private readonly Func<ISmtpClient> _clientFactory;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the SmtpEmailNotifier class.
    /// Configures the Polly pipeline that repeats a failed attempt.
    /// </summary>
    /// <param name="clientFactory">Creates the client for each attempt. Only tests need to replace it.</param>
    /// <param name="timeProvider">Clock for the time limit and the pauses. Only tests need to replace it.</param>
    public SmtpEmailNotifier(IOptions<MonitorSettings> options, ILogger<SmtpEmailNotifier> logger,
        Func<ISmtpClient>? clientFactory = null, TimeProvider? timeProvider = null)
    {
        _options = options;
        _logger = logger;
        _clientFactory = clientFactory ?? (() => new SmtpClient());
        _timeProvider = timeProvider ?? TimeProvider.System;

        _retries = new ResiliencePipelineBuilder { TimeProvider = _timeProvider }
            .AddRetry(new RetryStrategyOptions
            {
                MaxRetryAttempts = MaxRetries,
                Delay = TimeSpan.FromSeconds(2),
                BackoffType = DelayBackoffType.Exponential,
                // A failed login is not repeated, because too many of them could lock the account. A rejected email would be rejected again.
                // A check is only cancelled when Warden is stopped.
                ShouldHandle = new PredicateBuilder().Handle<Exception>(ex => ex is not (AuthenticationException or EmailRejectedException or OperationCanceledException)),
                OnRetry = retry =>
                {
                    _logger.LogWarning("The mail server cannot be used. Retrying ({RetryCount}/{MaxRetries}) in {Delay}s. Reason: {Error}",
                        retry.AttemptNumber + 1, MaxRetries, retry.RetryDelay.TotalSeconds, retry.Outcome.Exception?.Message);
                    return default;
                }
            })
            .Build();
    }

    /// <summary>
    /// Asynchronously sends an email alert using the configured SMTP settings.
    /// Retries automatically on failure according to the configured Polly pipeline.
    /// If the last retry fails as well, its error is thrown, so the caller knows that the alert has not been sent.
    /// </summary>
    public async Task SendAlertAsync(string pairName, string subject, string message)
    {
        SmtpSettings smtpConfig = _options.Value.Smtp;

        await _retries.ExecuteAsync(async _ =>
        {
            MimeMessage email = new();
            email.From.Add(new MailboxAddress("Warden Monitor", smtpConfig.FromEmail));
            email.To.Add(new MailboxAddress("Admin", smtpConfig.ToEmail));
            email.Subject = $"[Warden] {pairName}: {subject}";

            email.Body = new TextPart(MimeKit.Text.TextFormat.Plain)
            {
                Text = message
            };

            await UseServerAsync((client, ct) => client.SendAsync(email, ct));
            _logger.LogInformation("Email alert sent successfully for pair {PairName}", pairName);
        });
    }

    /// <inheritdoc/>
    /// <remarks>Retries automatically on failure, like <see cref="SendAlertAsync"/>.</remarks>
    public async Task CheckConnectionAsync(CancellationToken ct)
        => await _retries.ExecuteAsync(async token => await UseServerAsync((_, _) => Task.CompletedTask, token), ct);

    /// <summary>
    /// Connects to the mail server, logs in if this is configured, and then performs the action.
    /// </summary>
    /// <exception cref="TimeoutException">The attempt took too long.</exception>
    /// <exception cref="EmailRejectedException">The mail server does not accept the content of the email.</exception>
    private async Task UseServerAsync(Func<ISmtpClient, CancellationToken, Task> action, CancellationToken ct = default)
    {
        SmtpSettings smtpConfig = _options.Value.Smtp;
        using ISmtpClient client = _clientFactory();
        using CancellationTokenSource timeLimit = new(AttemptTimeout, _timeProvider);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(timeLimit.Token, ct);
        client.CheckCertificateRevocation = smtpConfig.CheckCertificateRevocation;

        try
        {
            await client.ConnectAsync(smtpConfig.Host, smtpConfig.Port, GetSocketOptions(smtpConfig.Security), timeout.Token);

            if (!string.IsNullOrEmpty(smtpConfig.Username) && !string.IsNullOrEmpty(smtpConfig.Password))
            {
                if (!client.IsEncrypted) // This is only possible with Auto.
                    throw new InvalidOperationException("The mail server does not support encryption, so the password was not sent.");

                await client.AuthenticateAsync(smtpConfig.Username, smtpConfig.Password, timeout.Token);
            }

            await action(client, timeout.Token);
        }
        catch (OperationCanceledException) when (timeLimit.IsCancellationRequested)
        {
            throw new TimeoutException($"The mail server did not finish within {AttemptTimeout.TotalSeconds} seconds.");
        }
        catch (SmtpCommandException ex) when (ex.ErrorCode == SmtpErrorCode.MessageNotAccepted && (int)ex.StatusCode >= 500)
        {
            // A 4xx code stands for a temporary problem. All other errors, for example an unknown recipient, affect every email.
            throw new EmailRejectedException($"The mail server has rejected the email: {ex.Message}", ex);
        }

        try
        {
            await client.DisconnectAsync(true, timeout.Token);
        }
        catch (Exception ex)
        {
            // The server may already have accepted an email. An error here must not lead to a retry, which would send it again.
            _logger.LogDebug(ex, "The connection to the mail server was not closed correctly");
        }
    }

    private static SecureSocketOptions GetSocketOptions(SmtpSecurity security) => security switch
    {
        SmtpSecurity.StartTls => SecureSocketOptions.StartTls,
        SmtpSecurity.SslOnConnect => SecureSocketOptions.SslOnConnect,
        SmtpSecurity.None => SecureSocketOptions.None,
        _ => SecureSocketOptions.Auto
    };
}
