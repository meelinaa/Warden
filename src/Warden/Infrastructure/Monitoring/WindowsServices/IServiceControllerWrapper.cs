using System.ServiceProcess;

namespace Warden.Infrastructure.Monitoring.WindowsServices;

public interface IServiceControllerWrapper : IDisposable
{
    ServiceControllerStatus Status { get; }
    void Start();
    void Stop();
    void Continue();
    void Refresh();
}
