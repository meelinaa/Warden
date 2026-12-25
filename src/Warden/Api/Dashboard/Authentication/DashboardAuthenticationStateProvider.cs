using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;

namespace Warden.Api.Dashboard;

/// <summary>
/// An open dashboard keeps its connection for a long time. Without this check, it would stay signed in after the sign-in has expired
/// or the password has been changed.
/// </summary>
public class DashboardAuthenticationStateProvider(DashboardLogin login, ILoggerFactory loggerFactory)
    : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    /// <inheritdoc/>
    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(1);

    /// <inheritdoc/>
    protected override Task<bool> ValidateAuthenticationStateAsync(AuthenticationState authenticationState, CancellationToken cancellationToken)
        => Task.FromResult(authenticationState.User.Identity?.IsAuthenticated != true || login.IsValid(authenticationState.User));
}
