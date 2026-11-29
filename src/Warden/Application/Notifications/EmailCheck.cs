using Microsoft.Extensions.Options;
using Warden.Application.Configuration;

namespace Warden.Application.Notifications;

/// <summary>
/// Checks the connection to the mail server when Warden starts and then once a day, without sending an email.
/// Otherwise, a wrong setting or an expired password would only be noticed when an alert cannot be sent.
/// </summary>
public class EmailCheck(IEmailNotifier emailNotifier, IOptions<MonitorSettings> options, ILogger<EmailCheck> logger, TimeProvider timeProvider) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    /// <summary>
    /// After failed checks, the pauses grow from 5 minutes to 1 hour. More frequent failed logins could lock the account.
    /// </summary>
    private static readonly TimeSpan FirstRetryPause = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan MaxRetryPause = TimeSpan.FromHours(1);

    private string? _lastResult;

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Value.MonitorPairs.Count == 0)
            return; // Without pairs, there are no alerts.

        int failures = 0;
        while (true) // The host ends this with the token when Warden is stopped.
        {
            Exception? error = null;
            try
            {
                await emailNotifier.CheckConnectionAsync(stoppingToken);
                failures = 0;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                error = ex;
                failures++;
            }

            LogNewResult(error);
            await Task.Delay(GetPause(failures), timeProvider, stoppingToken);
        }
    }

    private static TimeSpan GetPause(int failures) => failures == 0
        ? Interval
        : TimeSpan.FromMinutes(Math.Min(MaxRetryPause.TotalMinutes, FirstRetryPause.TotalMinutes * Math.Pow(2, failures - 1)));

    /// <summary>
    /// Logs the result if it is different from the last one. Otherwise, a permanent error would fill the log.
    /// </summary>
    private void LogNewResult(Exception? error)
    {
        string result = error?.Message ?? "";
        if (result == _lastResult)
            return;

        _lastResult = result;
        SmtpSettings smtp = options.Value.Smtp;

        if (error is null)
            logger.LogInformation("Warden can use the mail server {Host}:{Port}.", smtp.Host, smtp.Port);
        else
            logger.LogError(error, "Warden cannot use the mail server {Host}:{Port}, so it cannot send any alerts: {Error}. Check the settings in 'Smtp'.",
                smtp.Host, smtp.Port, error.Message.TrimEnd('.'));
    }
}
