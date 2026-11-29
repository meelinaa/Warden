using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Warden.Application.Configuration;

namespace Warden.IntegrationTests;

/// <summary>
/// Starts the real application (Program.cs) in memory, including dependency injection, the worker and all endpoints.
/// All monitor pairs are removed, so a test run never starts, stops or pings anything on the machine it runs on.
/// </summary>
public class WardenApplicationFactory : WebApplicationFactory<Program>
{
    /// <inheritdoc/>
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services =>
            services.PostConfigure<MonitorSettings>(settings => settings.MonitorPairs.Clear()));
    }
}
