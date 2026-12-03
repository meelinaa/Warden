using Warden.Domain.Monitoring;

namespace Warden.Infrastructure.Monitoring.Targets;

/// <summary>
/// Writes the log of a target. During a long outage, the same problem occurs again and again. To keep the log readable,
/// health checks are only logged when their result changes, and a lasting problem is repeated once per hour.
/// The same stack trace is also logged at most once per hour, even if the target keeps changing between several problems.
/// </summary>
internal sealed class TargetLog(ILogger logger, string target, TimeProvider timeProvider)
{
    private static readonly TimeSpan RepeatInterval = TimeSpan.FromHours(1);

    private readonly HashSet<string> _knownProblems = [];
    private long _knownSince;
    private (HealthStatus Status, string? Problem)? _lastCheck;

    /// <summary>
    /// Logs the result of a health check if it has changed, or if its problem has not been logged for an hour.
    /// </summary>
    public void WriteCheck(CheckReport report)
    {
        bool isNewProblem = report.Problem is not null && IsNew(report.Problem);
        bool hasChanged = _lastCheck != (report.Status, report.Problem);
        _lastCheck = (report.Status, report.Problem);
        string status = report.Status.ToString(); // Otherwise, it would be in quotes in the log file.

        if (report.Problem is not null && (isNewProblem || hasChanged))
            logger.LogWarning(isNewProblem ? report.Error : null, "{Target}: {Status}. {Problem}", target, status, report.Problem);
        else if (hasChanged)
            logger.LogInformation("{Target}: {Status}", target, status);
    }

    /// <summary>
    /// Logs an error with its stack trace if it has not been logged in the last hour. A repeated error
    /// is not lost, because the caller also throws it, and its message is then logged.
    /// </summary>
    /// <param name="operation">What failed, for example "start".</param>
    public void WriteError(string operation, Exception error)
    {
        if (IsNew($"{operation}: {error.Message}"))
            logger.LogError(error, "{Target}: Failed to {Operation}", target, operation);
    }

    private bool IsNew(string problem)
    {
        if (_knownProblems.Count > 0 && timeProvider.GetElapsedTime(_knownSince) >= RepeatInterval)
            _knownProblems.Clear();

        if (_knownProblems.Count == 0)
            _knownSince = timeProvider.GetTimestamp();

        return _knownProblems.Add(problem);
    }
}
