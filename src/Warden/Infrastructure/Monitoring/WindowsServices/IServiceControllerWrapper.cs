using System.Runtime.Versioning;
using System.ServiceProcess;

namespace Warden.Infrastructure.Monitoring.WindowsServices;

[SupportedOSPlatform("windows")]
public interface IServiceControllerWrapper : IDisposable
{
    ServiceControllerStatus Status { get; }
    void Start();
    void Stop();
    void Continue();
    void Refresh();

    /// <summary>
    /// Returns the running services that depend on this one, directly or indirectly. Windows stops them together with it.
    /// </summary>
    string[] GetRunningDependents();
}
