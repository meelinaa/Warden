namespace Warden.Application.Monitoring;

/// <summary>
/// Shows which pairs are in maintenance mode. Their services are only checked, but neither started nor stopped.
/// </summary>
public interface IMaintenanceMode
{
    /// <summary>
    /// Returns true if the pair is in maintenance mode now.
    /// </summary>
    /// <param name="ct">Cancelled when Warden is stopped or the pair is removed.</param>
    Task<bool> IsActiveAsync(string pairName, CancellationToken ct);
}
