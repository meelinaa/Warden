using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;
using Warden.Application.Notifications;
using Warden.Domain.StateMachine;
using Warden.Infrastructure.Monitoring.Targets;

namespace Warden.IntegrationTests;

public class HealthEndpointTests
{
    /// <summary>
    /// Starts Warden with a configured pair but without the worker, so nothing is monitored.
    /// </summary>
    private static WebApplicationFactory<Program> CreateFactoryWithoutWorker(WardenApplicationFactory baseFactory)
        => baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.Remove(services.Single(service => service.ImplementationType == typeof(Worker)));
            services.PostConfigure<MonitorSettings>(settings => settings.MonitorPairs.Add(new MonitorPairConfig
            {
                Name = "Shop",
                Main = new MonitorTargetConfig { Type = "Ping", HealthCheckUrl = "http://localhost" },
                Fallback = new MonitorTargetConfig { Type = "None" }
            }));
        }));

    // [C]ROSS-CHECK: Warden answers, but it does not monitor the pair. Only /health/live ignores this,
    // because restarting Warden would probably not help.
    [Fact]
    public async Task Get_ShowsWhetherPairsAreMonitored()
    {
        // Arrange
        using var baseFactory = new WardenApplicationFactory();
        using var factory = CreateFactoryWithoutWorker(baseFactory);
        using var client = factory.CreateClient();

        async Task AssertAnswersAsync(HttpStatusCode expectedStatus, string expectedContent)
        {
            foreach (var path in new[] { "/health", "/health/ready" })
            {
                var response = await client.GetAsync(path);
                Assert.Equal((expectedStatus, expectedContent), (response.StatusCode, await response.Content.ReadAsStringAsync()));
                Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            }

            var live = await client.GetAsync("/health/live");
            Assert.Equal((HttpStatusCode.OK, "{\"status\":\"Healthy\",\"problem\":null}"), (live.StatusCode, await live.Content.ReadAsStringAsync()));
        }

        // Act & Assert
        await AssertAnswersAsync(HttpStatusCode.ServiceUnavailable, "{\"status\":\"Unhealthy\",\"problem\":\"Pair 'Shop' is not monitored, see the log.\"}");

        var machine = new PairStateMachine("Shop", new NoOpMonitor(), new NoOpMonitor());
        await machine.TickAsync(CancellationToken.None);
        factory.Services.GetRequiredService<PairManager>().Register("Shop", machine);
        await AssertAnswersAsync(HttpStatusCode.OK, "{\"status\":\"Healthy\",\"problem\":null}");
    }

    // [E]RROR: Warden checks the mail server when it starts. Only /health shows a problem with it, because Warden still monitors
    // all pairs. If there are several problems, all of them are shown.
    [Fact]
    public async Task Get_ShowsEmailProblem_OnlyInHealth()
    {
        // Arrange
        using var baseFactory = new WardenApplicationFactory();
        using var factory = CreateFactoryWithoutWorker(baseFactory).WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton(new EmailStatus(new FakeEmailNotifier(new IOException("No connection"))))));
        using var client = factory.CreateClient();

        async Task<(HttpStatusCode, string)> GetAsync(string path)
        {
            var response = await client.GetAsync(path);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        for (var i = 0; i < 100 && factory.Services.GetRequiredService<EmailStatus>().Problem is null; i++)
            await Task.Delay(50); // The check runs in the background.

        // Act & Assert
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "{\"status\":\"Unhealthy\",\"problem\":\"Pair 'Shop' is not monitored, see the log.\"}"),
            await GetAsync("/health/ready"));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "{\"status\":\"Unhealthy\",\"problem\":\"Pair 'Shop' is not monitored, see the log. No emails can be sent: No connection\"}"),
            await GetAsync("/health"));

        var machine = new PairStateMachine("Shop", new NoOpMonitor(), new NoOpMonitor());
        await machine.TickAsync(CancellationToken.None);
        factory.Services.GetRequiredService<PairManager>().Register("Shop", machine);
        Assert.Equal((HttpStatusCode.OK, "{\"status\":\"Healthy\",\"problem\":null}"), await GetAsync("/health/ready"));
        Assert.Equal((HttpStatusCode.OK, "{\"status\":\"Degraded\",\"problem\":\"No emails can be sent: No connection\"}"), await GetAsync("/health"));
    }

    // [C]ROSS-CHECK: All emails go through EmailStatus. Otherwise, /health would not know whether an email has failed.
    [Fact]
    public void Host_SendsAllEmails_WithEmailStatus()
    {
        // Arrange
        using var factory = new WardenApplicationFactory();

        // Act & Assert
        Assert.Same(factory.Services.GetRequiredService<EmailStatus>(), factory.Services.GetRequiredService<IEmailNotifier>());
    }

    // [B]OUNDARY: Without pairs, the answer names the problem, but it is not an error
    [Theory]
    [InlineData("/health")]
    [InlineData("/health/ready")]
    public async Task Get_IsDegraded_WithoutPairs(string path)
    {
        // Arrange
        using var factory = new WardenApplicationFactory();
        using var client = factory.CreateClient();

        // Act
        var response = await client.GetAsync(path);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"status\":\"Degraded\",\"problem\":\"No pairs are configured", await response.Content.ReadAsStringAsync());
    }
}
