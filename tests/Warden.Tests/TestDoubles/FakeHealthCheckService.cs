using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Warden.Tests.TestDoubles;

/// <summary>
/// Returns a report that a test sets, instead of running the health checks.
/// </summary>
public sealed class FakeHealthCheckService : HealthCheckService
{
    public HealthReport Report { get; set; } = new(new Dictionary<string, HealthReportEntry>(), TimeSpan.Zero);

    public override Task<HealthReport> CheckHealthAsync(Func<HealthCheckRegistration, bool>? predicate, CancellationToken cancellationToken = default)
        => Task.FromResult(Report);
}
