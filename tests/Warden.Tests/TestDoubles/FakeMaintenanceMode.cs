using Warden.Application.Monitoring;

namespace Warden.Tests.TestDoubles;

/// <summary>
/// Maintenance mode that a test can turn on and off. It is the same for all pairs.
/// </summary>
public sealed class FakeMaintenanceMode : IMaintenanceMode
{
    private volatile bool _isActive;

    public bool IsActive { set => _isActive = value; }

    public Task<bool> IsActiveAsync(string pairName, CancellationToken ct) => Task.FromResult(_isActive);
}
