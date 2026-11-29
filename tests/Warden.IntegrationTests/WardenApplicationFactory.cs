using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Warden.Application.Configuration;
using Warden.Application.Notifications;
using Xunit.Sdk;
using Xunit.v3;

// All tests start Warden in the same folder. At the same time, they would disturb each other, because they share
// maintenance.txt and the log files. Serilog writes no log if too many hosts open its files at once.
[assembly: Parallelization(Mode = ParallelMode.None)]

namespace Warden.IntegrationTests;

/// <summary>
/// Starts the real application (Program.cs) in memory, including dependency injection, the worker and all endpoints.
/// All monitor pairs are removed, so a test run never starts, stops or pings anything on the machine it runs on.
/// It does not contact a mail server either.
/// </summary>
public class WardenApplicationFactory : WebApplicationFactory<Program>
{
    /// <inheritdoc/>
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseContentRoot(AppContext.BaseDirectory); // Like in production. By default, it would depend on the current folder.
        builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<MonitorSettings>(settings => settings.MonitorPairs.Clear());
            services.AddSingleton(new EmailStatus(new FakeEmailNotifier()));
        });
    }
}
