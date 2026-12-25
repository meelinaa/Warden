using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using Docker.DotNet;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warden.Api.Contracts;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;
using Warden.Domain.Monitoring;

namespace Warden.IntegrationTests;

public class HostStartTests(WardenApplicationFactory factory) : IClassFixture<WardenApplicationFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    // [R]IGHT: The host starts (all services can be resolved) and every public endpoint answers
    [Theory]
    [InlineData("/health")]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    [InlineData("/api/v1/pairs")]
    [InlineData("/openapi/v1.json")]
    [InlineData("/scalar/v1")]
    public async Task Get_ReturnsOk_ForEveryPublicEndpoint(string path)
    {
        // Act
        var response = await _client.GetAsync(path);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // [I]NVERSE: In production, the API is available, but its documentation is only needed for development
    [Theory]
    [InlineData("/openapi/v1.json", HttpStatusCode.NotFound)]
    [InlineData("/scalar", HttpStatusCode.NotFound)]
    [InlineData("/scalar/v1", HttpStatusCode.NotFound)]
    [InlineData("/api/v1/pairs", HttpStatusCode.OK)]
    [InlineData("/health", HttpStatusCode.OK)]
    public async Task Get_HidesDocumentation_InProduction(string path, HttpStatusCode expected)
    {
        // Arrange
        using var productionFactory = factory.WithWebHostBuilder(builder => builder.UseEnvironment("Production"));
        using var client = productionFactory.CreateClient();

        // Act
        var response = await client.GetAsync(path);

        // Assert
        Assert.Equal(expected, response.StatusCode);
    }

    // [R]IGHT: The admin learns from the log if every user of the computer can open the files of Warden. By default, this is
    // the case in C:\Program Files on Windows and in a folder that was created with the usual rights on Linux.
    [Fact]
    public void Host_Warns_WhenEveryUserCanReadItsData()
    {
        // Arrange
        var folder = Directory.CreateTempSubdirectory("warden-test-");
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var security = folder.GetAccessControl();
                security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                    FileSystemRights.Read, InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                folder.SetAccessControl(security);
            }
            else
            {
                folder.UnixFileMode |= UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
            }

            var log = new WarningLog();
            using var baseFactory = new WardenApplicationFactory { DataFolder = folder.FullName };
            using var warnedFactory = baseFactory.WithWebHostBuilder(
                builder => builder.ConfigureServices(services => services.AddSingleton<ILoggerProvider>(log)));

            // Act
            using var client = warnedFactory.CreateClient();

            // Assert
            Assert.Single(log.Entries, entry => entry.Message.StartsWith($"Every user of this computer can read the files in {folder.FullName}."));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    // [E]RROR: When Warden is stopped, a running failover must be completed. Windows services can need up to 3 minutes for it.
    // After that, Warden needs up to 30 seconds to send its emails.
    // With the default of 30 seconds, possibly neither the main service nor the fallback would be running.
    [Fact]
    public void Host_WaitsLongEnoughForRunningFailover()
    {
        // Act
        var options = factory.Services.GetRequiredService<IOptions<HostOptions>>().Value;

        // Assert
        Assert.Equal(TimeSpan.FromMinutes(4), options.ShutdownTimeout);
    }

    // [R]IGHT: Docker has a different address on Windows and Linux
    [Fact]
    public void DockerClient_UsesAddressOfOperatingSystem()
    {
        // Arrange
        var expected = OperatingSystem.IsWindows() ? "npipe://./pipe/docker_engine" : "unix:/var/run/docker.sock";

        // Act
        var client = factory.Services.GetRequiredService<IDockerClient>();

        // Assert
        Assert.Equal(new Uri(expected), client.Configuration.EndpointBaseUri);
    }

    // [R]IGHT: The host also starts the worker. Without it, the API would answer, but nothing would be monitored.
    [Fact]
    public void Worker_IsStartedWithTheHost()
    {
        // Act
        var worker = Assert.Single(factory.Services.GetServices<IHostedService>().OfType<Worker>());

        // Assert
        Assert.NotNull(worker.ExecuteTask); // Only set once the host has started the worker
        Assert.False(worker.ExecuteTask.IsFaulted);
    }

    // [E]RROR: If no pair can be monitored, Warden ends with an error. Otherwise, systemd or Docker would think that
    // someone has stopped it on purpose, and would not start it again. Before .NET 11, the exit code was 0.
    [Fact]
    public async Task Host_EndsWithError_WhenNoPairCanBeMonitored()
    {
        // Arrange: Disposing a factory stops its host again, so it would throw the same error. Only the host is disposed.
        // If the host failed too early, the factory could not return it any more.
        using var mayFail = new ManualResetEventSlim();
        var failingFactory = new WardenApplicationFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<MonitorSettings>(settings => settings.MonitorPairs.Add(new MonitorPairConfig
            {
                Name = "Shop",
                Main = new MonitorTargetConfig { Type = "Ping", HealthCheckUrl = "http://localhost" },
                Fallback = new MonitorTargetConfig { Type = "None" }
            }));
            services.AddSingleton<IMonitorTargetFactory>(new FailingTargetFactory(mayFail));
        }));
        using var host = failingFactory.Services.GetRequiredService<IHost>();

        // Act: The wait begins before the host may fail. Afterwards, the host may already be disposed, and its error would be lost.
        var shutdown = host.WaitForShutdownAsync();
        mayFail.Set();
        var error = await Record.ExceptionAsync(() => shutdown.WaitAsync(TimeSpan.FromSeconds(10)));

        // Assert
        Assert.Equal("This target cannot be created.", error?.Message);
    }

    // [B]OUNDARY: Without pairs the API returns an empty list. This also proves that no test monitors real targets.
    [Fact]
    public async Task GetPairs_ReturnsEmptyList_WhenNoPairsAreConfigured()
    {
        // Act
        var pairs = await _client.GetFromJsonAsync<List<PairStatusDto>>("/api/v1/pairs");

        // Assert
        Assert.NotNull(pairs);
        Assert.Empty(pairs);
    }

    // [B]OUNDARY: Unknown pairs are answered with 404
    [Fact]
    public async Task GetPairByName_ReturnsNotFound_WhenPairDoesNotExist()
    {
        // Act
        var response = await _client.GetAsync("/api/v1/pairs/UnknownPair");

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private sealed class FailingTargetFactory(ManualResetEventSlim mayFail) : IMonitorTargetFactory
    {
        public IMonitorTarget Create(MonitorTargetConfig config)
        {
            mayFail.Wait(TimeSpan.FromSeconds(20));
            throw new InvalidOperationException("This target cannot be created.");
        }
    }
}
