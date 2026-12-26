using System.ServiceProcess;
using Warden.Infrastructure.Monitoring.WindowsServices;

namespace Warden.Tests.TestDoubles;

/// <summary>
/// In-memory Windows service. Like a real one, it needs some time for each status change
/// and only shows a new status after a refresh.
/// </summary>
/// <param name="nextStatus">The status to which the service is already changing, if it is.</param>
public sealed class FakeWindowsService(TimeProvider time, ServiceControllerStatus status, ServiceControllerStatus? nextStatus = null) : IServiceControllerWrapper
{
    private ServiceControllerStatus? _nextStatus = nextStatus;
    private DateTimeOffset _changeStarted = time.GetUtcNow();

    public ServiceControllerStatus Status { get; private set; } = status;

    /// <summary>
    /// How long each status change takes.
    /// </summary>
    public TimeSpan ChangeDuration { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The status after a start. With Stopped, the service fails while it is starting.
    /// </summary>
    public ServiceControllerStatus StatusAfterStart { get; init; } = ServiceControllerStatus.Running;

    /// <summary>
    /// The status after a stop. With Running, for example, something else starts the service again before its status is checked.
    /// </summary>
    public ServiceControllerStatus StatusAfterStop { get; init; } = ServiceControllerStatus.Stopped;

    /// <summary>
    /// Running services that depend on this one. Windows stops them before it stops this service.
    /// </summary>
    public string[] RunningDependents { get; set; } = [];

    /// <summary>
    /// All requests with the status in which they arrived, for example "Stop (Running)".
    /// </summary>
    public List<string> Requests { get; } = [];

    public void Start() => HandleRequest("Start", ServiceControllerStatus.StartPending, StatusAfterStart);

    public void Stop()
    {
        RunningDependents = [];
        HandleRequest("Stop", ServiceControllerStatus.StopPending, StatusAfterStop);
    }

    public string[] GetRunningDependents() => RunningDependents;

    public void Continue() => HandleRequest("Continue", ServiceControllerStatus.ContinuePending, ServiceControllerStatus.Running);

    public void Refresh()
    {
        if (_nextStatus is { } next && time.GetUtcNow() - _changeStarted >= ChangeDuration)
            (Status, _nextStatus) = (next, null);
    }

    public void Dispose()
    {
    }

    private void HandleRequest(string request, ServiceControllerStatus change, ServiceControllerStatus result)
    {
        Requests.Add($"{request} ({Status})");
        (Status, _nextStatus, _changeStarted) = (change, result, time.GetUtcNow());
    }
}
