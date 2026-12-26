using System.Runtime.Versioning;

namespace Warden.Infrastructure.Storage;

/// <summary>
/// Warns when Warden starts if every user of the computer can open the folder with its data. Whoever can change these files decides
/// which services Warden starts and stops, and whoever can read them sees the recipients of the emails.
/// Warden only reports this and does not change any rights, so this check can never prevent the monitoring.
/// </summary>
public sealed class DataFolderCheck(string folder, ILogger<DataFolderCheck> logger) : IHostedService
{
    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            StorageFile.CreateFolder(folder); // Otherwise, there would be nothing to check at the first start.

            (bool canRead, bool canChange) = OperatingSystem.IsWindows()
                ? WindowsFolderRights.GetRightsOfAllUsers(folder)
                : GetUnixRightsOfAllUsers(folder);

            if (canRead || canChange)
                Warn(canChange);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Warden cannot check who can open the folder {Folder} ({Error}).", folder, ex.Message);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private void Warn(bool canChange) => logger.LogWarning(
        "Every user of this computer can {Access} the files in {Folder}. They contain the pairs, the recipients of the emails and the emails "
            + "that have not been sent yet.{Risk} Only administrators and Warden itself need access. Protect the folder with: {Command}",
        canChange ? "change" : "read",
        folder,
        canChange ? " Whoever changes them decides which services Warden starts and stops." : "",
        OperatingSystem.IsWindows() ? @".\scripts\warden.ps1 protect (as administrator)" : $"chmod 700 \"{folder}\"");

    /// <summary>
    /// Whoever may enter the folder can also read a file in it, because the names of the files are known.
    /// </summary>
    [UnsupportedOSPlatform("windows")]
    private static (bool CanRead, bool CanChange) GetUnixRightsOfAllUsers(string folder)
    {
        UnixFileMode mode = File.GetUnixFileMode(folder);
        return ((mode & (UnixFileMode.OtherRead | UnixFileMode.OtherExecute)) != 0, (mode & UnixFileMode.OtherWrite) != 0);
    }
}
