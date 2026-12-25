using Microsoft.AspNetCore.Components.Authorization;

namespace Warden.Api.Dashboard;

/// <summary>
/// Checks the sign-in again before every change. A button that is shown to a signed-in user is not enough,
/// because the sign-in may have expired since the page was opened.
/// </summary>
public static class SignedInUser
{
    /// <summary>
    /// Returns the name of the signed-in user, or null if nobody is signed in.
    /// </summary>
    public static async Task<string?> GetAsync(AuthenticationStateProvider provider, DashboardLogin login)
    {
        AuthenticationState state = await provider.GetAuthenticationStateAsync();
        return login.IsValid(state.User) ? state.User.Identity!.Name : null;
    }
}
