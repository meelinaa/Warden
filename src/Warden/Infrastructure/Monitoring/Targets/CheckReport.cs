using Warden.Domain.Monitoring;

namespace Warden.Infrastructure.Monitoring.Targets;

/// <summary>
/// The result of a health check.
/// </summary>
/// <param name="Problem">Why the check failed. Null for everything that can be normal, for example a stopped fallback.</param>
/// <param name="Error">The error that caused the problem, if there is one.</param>
internal sealed record CheckReport(HealthStatus Status, string? Problem = null, Exception? Error = null);
