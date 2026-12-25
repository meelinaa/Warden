using System.Security.Claims;

namespace Warden.Api.Dashboard;

/// <summary>
/// The result of a sign-in.
/// </summary>
/// <param name="User">The signed-in user, or null if the sign-in has failed.</param>
/// <param name="Error">Why the sign-in has failed.</param>
public sealed record LoginResult(ClaimsPrincipal? User, string? Error)
{
    public static LoginResult Succeed(ClaimsPrincipal user) => new(user, null);

    public static LoginResult Fail(string error) => new(null, error);
}
