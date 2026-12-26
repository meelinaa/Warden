namespace Warden.Api.Dashboard;

/// <summary>
/// What is entered on the sign-in page.
/// </summary>
public sealed class LoginInput
{
    public string Username { get; set; } = "";

    public string Password { get; set; } = "";
}
