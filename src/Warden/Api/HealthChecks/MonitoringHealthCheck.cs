using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;
using Warden.Domain.StateMachine;

namespace Warden.Api.HealthChecks;

/// <summary>
/// Checks whether Warden really monitors all configured pairs.
/// A service that is down does not matter here, because this is not a problem of Warden itself.
/// </summary>
public class MonitoringHealthCheck(PairManager pairManager, IOptions<MonitorSettings> options, TimeProvider timeProvider) : IHealthCheck
{
    /// <summary>
    /// How long a check may be overdue. It has to wait while Warden starts and stops services, which can take some minutes.
    /// </summary>
    private static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    /// <inheritdoc/>
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        List<MonitorPairConfig> pairs = options.Value.MonitorPairs;
        string problems = string.Join(" ", pairs.Select(FindProblem).OfType<string>());

        if (problems != "")
            return Task.FromResult(HealthCheckResult.Unhealthy(problems));

        return Task.FromResult(pairs.Count > 0
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Degraded("No pairs are configured, so nothing is monitored."));
    }

    /// <summary>
    /// Writes the answer as JSON. Without this, it would not contain the problems.
    /// </summary>
    public static Task WriteResponseAsync(HttpContext context, HealthReport report)
    {
        string problems = string.Join(" ", report.Entries.Values.Select(entry => entry.Description).OfType<string>());
        return context.Response.WriteAsJsonAsync(new
        {
            Status = report.Status.ToString(),
            Problem = problems != "" ? problems : null
        });
    }

    private string? FindProblem(MonitorPairConfig pair)
    {
        PairStateMachine? machine = pairManager.Get(pair.Name);
        if (machine is null)
            return $"Pair '{pair.Name}' is not monitored, see the log.";

        if (machine.Snapshot.LastCheckedAt is not { } lastCheckedAt)
            return $"Pair '{pair.Name}' has not been checked yet.";

        TimeSpan limit = 2 * TimeSpan.FromSeconds(pair.HealthCheckIntervalSeconds) + Tolerance;
        return timeProvider.GetUtcNow() - lastCheckedAt > limit
            ? $"Pair '{pair.Name}' was last checked at {lastCheckedAt:u}."
            : null;
    }
}
