using System.ServiceProcess;
using Warden.Infrastructure.Monitoring.WindowsServices;

namespace Warden.Tests.TestDoubles;

/// <summary>
/// In-memory Windows service. Like a real one, it changes its status in steps: every refresh leads to the next one.
/// </summary>
public sealed class FakeWindowsService(ServiceControllerStatus status, params ServiceControllerStatus[] nextStatuses) : IServiceControllerWrapper
{
    private readonly Queue<ServiceControllerStatus> _nextStatuses = new(nextStatuses);

    public ServiceControllerStatus Status { get; private set; } = status;

    /// <summary>
    /// If true, the service reacts to requests but never finishes them.
    /// </summary>
    public bool Hangs { get; init; }

    /// <summary>
    /// All requests with the status in which they arrived, for example "Stop (Running)".
    /// </summary>
    public List<string> Requests { get; } = [];

    public void Start() => HandleRequest("Start", ServiceControllerStatus.StartPending, ServiceControllerStatus.Running);

    public void Stop() => HandleRequest("Stop", ServiceControllerStatus.StopPending, ServiceControllerStatus.Stopped);

    public void Refresh()
    {
        if (_nextStatuses.TryDequeue(out var nextStatus))
            Status = nextStatus;
    }

    public void Dispose()
    {
    }

    private void HandleRequest(string request, ServiceControllerStatus transition, ServiceControllerStatus result)
    {
        Requests.Add($"{request} ({Status})");
        Status = transition;
        _nextStatuses.Clear();
        if (!Hangs)
            _nextStatuses.Enqueue(result);
    }
}
