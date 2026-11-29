using System.Net;
using System.Net.Http.Json;
using Docker.DotNet;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Warden.Api.Contracts;
using Warden.Application.Monitoring;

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

    // [E]RROR: When Warden is stopped, a running failover must be completed. Windows services can need up to 3 minutes for it.
    // With the default of 30 seconds, possibly neither the main service nor the fallback would be running.
    [Fact]
    public void Host_WaitsLongEnoughForRunningFailover()
    {
        // Act
        var options = factory.Services.GetRequiredService<IOptions<HostOptions>>().Value;

        // Assert
        Assert.Equal(TimeSpan.FromMinutes(3), options.ShutdownTimeout);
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
}
