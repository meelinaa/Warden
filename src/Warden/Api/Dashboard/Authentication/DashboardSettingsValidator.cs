using Microsoft.Extensions.Options;

namespace Warden.Api.Dashboard;

/// <summary>
/// Checks the login when Warden starts and every time the settings change.
/// </summary>
public class DashboardSettingsValidator : IValidateOptions<DashboardSettings>
{
    /// <inheritdoc/>
    public ValidateOptionsResult Validate(string? name, DashboardSettings settings)
    {
        if (string.IsNullOrEmpty(settings.Username) != string.IsNullOrEmpty(settings.PasswordHash))
            return ValidateOptionsResult.Fail("Dashboard: Username and PasswordHash must either both be set or both be empty.");

        if (!string.IsNullOrEmpty(settings.PasswordHash) && !Application.Security.PasswordHash.IsValid(settings.PasswordHash))
        {
            return ValidateOptionsResult.Fail("Dashboard: PasswordHash is not valid. Create it with \".\\scripts\\warden.ps1 password\" "
                + "or \"Warden.exe hash-password\". The settings must never contain the password itself.");
        }

        return ValidateOptionsResult.Success;
    }
}
