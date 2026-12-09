using Warden.Application.Configuration;
using Warden.Application.Monitoring;

namespace Warden.Tests.TestDoubles;

/// <summary>
/// Remembers which pairs were started and stopped, without monitoring them.
/// </summary>
public sealed class FakePairMonitoring : IPairMonitoring
{
    public List<string> Started { get; } = [];

    public List<string> Stopped { get; } = [];

    /// <summary>
    /// Completes the stop of a pair. By default, it is stopped at once.
    /// </summary>
    public Task StopCompleted { get; set; } = Task.CompletedTask;

    public void Start(MonitorPairConfig pair) => Started.Add(pair.Name);

    public async Task StopAsync(string pairName)
    {
        await StopCompleted;
        Stopped.Add(pairName);
    }
}
