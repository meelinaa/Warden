using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Warden.Tests.TestDoubles;

/// <summary>
/// Returns a report that a test sets, instead of running the health checks.
/// </summary>
public sealed class FakeHealthCheckService : HealthCheckService
{
    public HealthReport Report { get; set; } = new(new Dictionary<string, HealthReportEntry>(), TimeSpan.Zero);

    /// <summary>
    /// The checks do not finish before this task.
    /// </summary>
    public Task Work { get; set; } = Task.CompletedTask;

    /// <summary>
    /// The token of the last call. It is cancelled if nobody needs the report any more.
    /// </summary>
    public CancellationToken Token { get; private set; }

    public int Calls { get; private set; }

    public override async Task<HealthReport> CheckHealthAsync(Func<HealthCheckRegistration, bool>? predicate, CancellationToken cancellationToken = default)
    {
        Token = cancellationToken;
        Calls++;
        await Work;
        return Report;
    }
}
