using Warden.Domain.Monitoring;

namespace Warden.Infrastructure.Monitoring.Targets;

/// <summary>
/// Checks that are used for several types of targets.
/// </summary>
internal static class HealthCheckHelper
{
    /// <summary>
    /// How long a URL may take to answer.
    /// </summary>
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Checks whether the URL answers successfully. Without a URL, there is nothing to check.
    /// </summary>
    public static async Task<CheckReport> CheckUrlHealthAsync(string? healthCheckUrl, HttpClient httpClient, TimeProvider timeProvider, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(healthCheckUrl))
            return new CheckReport(HealthStatus.Running);

        using CancellationTokenSource timeoutCts = new(TimeLimit, timeProvider);
        using CancellationTokenSource requestCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, ct);
        try
        {
            // Only the status code matters. Loading a large or slow content could take longer than the time limit.
            using HttpResponseMessage response = await httpClient.GetAsync(healthCheckUrl, HttpCompletionOption.ResponseHeadersRead, requestCts.Token);
            return response.IsSuccessStatusCode
                ? new CheckReport(HealthStatus.Running)
                : new CheckReport(HealthStatus.Crashed, $"The health check URL returned {(int)response.StatusCode} ({response.StatusCode}).");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // Warden is stopping. Unlike the time limit, this says nothing about the target.
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            return new CheckReport(HealthStatus.Crashed, $"The health check URL did not answer within {TimeLimit.TotalSeconds} seconds.");
        }
        catch (Exception ex)
        {
            return new CheckReport(HealthStatus.Crashed, $"The health check URL cannot be reached: {ex.Message}", ex);
        }
    }
}
