using System.Runtime.Versioning;
using System.ServiceProcess;

namespace Warden.Infrastructure.Monitoring.WindowsServices;

[SupportedOSPlatform("windows")]
public class ServiceControllerWrapper(string serviceName) : IServiceControllerWrapper
{
    private readonly ServiceController _controller = new ServiceController(serviceName);

    public ServiceControllerStatus Status => _controller.Status;

    public void Start() => _controller.Start();

    public void Stop() => _controller.Stop();

    public void Continue() => _controller.Continue();

    public void Refresh() => _controller.Refresh();

    public string[] GetRunningDependents()
    {
        ServiceController[] dependents = _controller.DependentServices;
        try
        {
            return [.. dependents
                .Where(dependent => dependent.Status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending))
                .Select(dependent => dependent.ServiceName)];
        }
        finally
        {
            foreach (ServiceController dependent in dependents)
                dependent.Dispose();

            _controller.Refresh(); // Otherwise, Stop() would use the disposed instances.
        }
    }

    public void Dispose()
    {
        _controller.Dispose();
        GC.SuppressFinalize(this);
    }
}
