using System.ServiceProcess;
using System.Threading.Tasks;

namespace Warden.Monitoring
{
    public interface IServiceControllerWrapper : IDisposable
    {
        ServiceControllerStatus Status { get; }
        void Start();
        void Stop();
        void Refresh();
    }

    public class ServiceControllerWrapper : IServiceControllerWrapper
    {
        private readonly ServiceController _controller;

        public ServiceControllerWrapper(string serviceName)
        {
            _controller = new ServiceController(serviceName);
        }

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
}
