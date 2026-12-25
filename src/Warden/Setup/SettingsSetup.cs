using Microsoft.Extensions.Options;
using Warden.Application.Configuration;

namespace Warden.Setup;

/// <summary>
/// Reads and checks the section "MonitorSettings" in the configuration.
/// </summary>
public static class SettingsSetup
{
    public static void AddMonitorSettings(this WebApplicationBuilder builder)
    {
        // Warden does not start with a wrong configuration. Without ErrorOnUnknownConfiguration, a typo in the name of a setting
        // would have no effect, and a value that cannot be read would even remove the whole pair without a message.
        MonitorSettingsValidator validator = new(OperatingSystem.IsWindows());
        builder.Services.AddSingleton(validator); // Also checks pairs that are added in the dashboard
        builder.Services.AddSingleton<IValidateOptions<MonitorSettings>>(validator);
        builder.Services.AddOptions<MonitorSettings>()
            .Bind(builder.Configuration.GetSection("MonitorSettings"), options => options.ErrorOnUnknownConfiguration = true)
            .ValidateOnStart();
    }
}
