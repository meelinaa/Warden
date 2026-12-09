using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Warden.Api.Dashboard;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Api.Dashboard;

public class DashboardAuthenticationStateProviderTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly DashboardLogin _login;
    private readonly Probe _sut;

    public DashboardAuthenticationStateProviderTests()
    {
        _login = new DashboardLogin(new TestOptionsMonitor<DashboardSettings>(new DashboardSettings { Username = "admin", PasswordHash = DashboardLoginTests.Hash }),
            NullLogger<DashboardLogin>.Instance, _time);
        _sut = new Probe(_login);
    }

    // [R]IGHT: An open dashboard checks the sign-in every minute, so it ends there as well when it expires
    [Fact]
    public async Task Validate_EndsExpiredSignIn_InOpenDashboard()
    {
        // Arrange
        var user = _login.SignIn("admin", "correct horse battery", "10.0.0.1").User!;

        // Act
        var beforeExpiry = await _sut.ValidateAsync(user);
        _time.Advance(DashboardLogin.SessionLength);
        var afterExpiry = await _sut.ValidateAsync(user);

        // Assert
        Assert.Equal((true, false), (beforeExpiry, afterExpiry));
        Assert.Equal(TimeSpan.FromMinutes(1), _sut.Interval);
    }

    // [B]OUNDARY: Without a sign-in, there is nothing to end
    [Fact]
    public async Task Validate_AcceptsAnonymousUser()
    {
        // Act & Assert
        Assert.True(await _sut.ValidateAsync(new ClaimsPrincipal(new ClaimsIdentity())));
    }

    /// <summary>
    /// Makes the check of the provider available to the tests.
    /// </summary>
    private sealed class Probe(DashboardLogin login) : DashboardAuthenticationStateProvider(login, NullLoggerFactory.Instance)
    {
        public TimeSpan Interval => RevalidationInterval;

        public Task<bool> ValidateAsync(ClaimsPrincipal user) => ValidateAuthenticationStateAsync(new AuthenticationState(user), CancellationToken.None);
    }
}
