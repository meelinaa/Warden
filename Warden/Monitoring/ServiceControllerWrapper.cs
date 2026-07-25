using System.ServiceProcess;
using Warden.Monitoring.Interfaces;

namespace Warden.Monitoring;

public class ServiceControllerWrapper(string serviceName) : IServiceControllerWrapper
{
    private readonly ServiceController _controller = new ServiceController(serviceName);

    public ServiceControllerStatus Status => _controller.Status;

    public void Start() => _controller.Start();

    public void Stop() => _controller.Stop();

    public void Refresh() => _controller.Refresh();

    public void Dispose()
    {
        _controller.Dispose();
        GC.SuppressFinalize(this);
    }
}
