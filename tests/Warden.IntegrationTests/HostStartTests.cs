using System.Net;
using System.Net.Http.Json;
using Warden.Api.Contracts;

namespace Warden.IntegrationTests;

public class HostStartTests(WardenApplicationFactory factory) : IClassFixture<WardenApplicationFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    // [R]IGHT: The host starts (all services can be resolved) and every public endpoint answers
    [Theory]
    [InlineData("/health")]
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
