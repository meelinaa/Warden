namespace Warden.Api.Dashboard;

/// <summary>
/// Who may add and remove pairs in the dashboard. Without a login, the dashboard only shows the pairs.
/// It belongs in appsettings.Production.json, which only administrators and the service can read.
/// </summary>
public class DashboardSettings
{
    public string? Username { get; set; }

    /// <summary>
    /// Created with <c>.\scripts\warden.ps1 password</c> or <c>Warden.exe hash-password</c>. Never the password itself.
    /// </summary>
    public string? PasswordHash { get; set; }

    /// <summary>
    /// True if someone can sign in.
    /// </summary>
    public bool IsLoginSetUp => !string.IsNullOrEmpty(Username) && !string.IsNullOrEmpty(PasswordHash);
}
