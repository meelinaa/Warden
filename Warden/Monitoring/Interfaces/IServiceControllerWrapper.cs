using System.ServiceProcess;

namespace Warden.Monitoring.Interfaces;

public interface IServiceControllerWrapper : IDisposable
{
    ServiceControllerStatus Status { get; }
    void Start();
    void Stop();
    void Refresh();
}
