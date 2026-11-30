namespace Warden.Application.Configuration;

/// <summary>
/// Finds the folder that contains appsettings.json.
/// </summary>
public static class SettingsFolder
{
    /// <summary>
    /// Returns the folder of the app, unless another one is set with --contentRoot or the environment variables
    /// DOTNET_CONTENTROOT or ASPNETCORE_CONTENTROOT. By default, .NET would use the current folder, which depends
    /// on how Warden is started. In the wrong folder, Warden would start without settings and monitor nothing.
    /// </summary>
    /// <param name="args">The command line of Warden.</param>
    public static string Find(string[] args)
    {
        // These are the same sources as in .NET. Later ones are more important.
        IConfiguration settings = new ConfigurationBuilder()
            .AddEnvironmentVariables("ASPNETCORE_")
            .AddEnvironmentVariables("DOTNET_")
            .AddCommandLine(args)
            .Build();

        return settings[HostDefaults.ContentRootKey] ?? AppContext.BaseDirectory;
    }
}
