using System.ServiceProcess;

namespace Warden.Infrastructure.Monitoring.WindowsServices;

public class ServiceControllerWrapper(string serviceName) : IServiceControllerWrapper
{
    private readonly ServiceController _controller = new ServiceController(serviceName);

    public ServiceControllerStatus Status => _controller.Status;

    public void Start() => _controller.Start();

    public void Stop() => _controller.Stop();

    public void Continue() => _controller.Continue();

    public void Refresh() => _controller.Refresh();

    public void Dispose()
    {
        _controller.Dispose();
        GC.SuppressFinalize(this);
    }
}
