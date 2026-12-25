using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Logging;
using Warden.Infrastructure.Storage;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Infrastructure.Storage;

public sealed class DataFolderCheckTests : IDisposable
{
    private readonly string _parent = Directory.CreateTempSubdirectory("warden-test-").FullName;
    private readonly string _folder;
    private readonly CapturingLogger<DataFolderCheck> _logger = new();

    public DataFolderCheckTests() => _folder = Path.Combine(_parent, "data"); // The folder does not exist yet.

    public void Dispose() => Directory.Delete(_parent, recursive: true);

    private async Task<string?> GetWarningAsync()
    {
        await new DataFolderCheck(_folder, _logger).StartAsync(CancellationToken.None);

        var entry = _logger.Entries.SingleOrDefault();
        Assert.True(entry is null or { Level: LogLevel.Warning });
        return entry?.Message;
    }

    /// <summary>
    /// Protects the folder like scripts/warden.ps1 and then gives an account additional rights.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void SetWindowsRights(string folder, string account, FileSystemRights rights, AccessControlType type = AccessControlType.Allow)
    {
        using var user = WindowsIdentity.GetCurrent();
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        AddRule(user.User!, FileSystemRights.FullControl, AccessControlType.Allow); // Otherwise, the test could not delete it.
        AddRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, AccessControlType.Allow);
        AddRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow);
        AddRule(new SecurityIdentifier(account), rights, type);
        Directory.CreateDirectory(folder);
        new DirectoryInfo(folder).SetAccessControl(security);

        void AddRule(SecurityIdentifier sid, FileSystemRights sidRights, AccessControlType ruleType) => security.AddAccessRule(new FileSystemAccessRule(
            sid, sidRights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, ruleType));
    }

    // [R]IGHT: By default, C:\Program Files allows every user to read. The admin learns what is in the files and how to protect them.
    [Theory]
    [InlineData("S-1-1-0")] // Everyone
    [InlineData("S-1-5-11")] // Authenticated Users
    [InlineData("S-1-5-32-545")] // Users
    [InlineData("S-1-5-21-1-2-3-513")] // Users of a domain
    [InlineData("S-1-5-4")] // Interactive
    [InlineData("S-1-2-0")] // Local
    [InlineData("S-1-5-2")] // Network
    [InlineData("S-1-5-32-546")] // Guests
    [InlineData("S-1-5-7")] // Anonymous
    [SupportedOSPlatform("windows")]
    public async Task StartAsync_Warns_WhenAllWindowsUsersCanRead(string account)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Linux has other rights.");

        // Arrange
        SetWindowsRights(_folder, account, FileSystemRights.ReadAndExecute);

        // Act
        var warning = await GetWarningAsync();

        // Assert
        Assert.StartsWith($"Every user of this computer can read the files in {_folder}.", warning);
        Assert.EndsWith(@"Protect the folder with: .\scripts\warden.ps1 protect (as administrator)", warning);
    }

    // [R]IGHT: This is worse, because these files decide which services Warden starts and stops. In a new folder on C:\, it is the default.
    [Theory]
    [InlineData(FileSystemRights.Modify)]
    [InlineData(FileSystemRights.CreateFiles)]
    [InlineData(FileSystemRights.AppendData)]
    [InlineData(FileSystemRights.Delete)]
    [InlineData(FileSystemRights.TakeOwnership)]
    [InlineData(FileSystemRights.ChangePermissions)]
    [InlineData(FileSystemRights.DeleteSubdirectoriesAndFiles)]
    [SupportedOSPlatform("windows")]
    public async Task StartAsync_Warns_WhenAllWindowsUsersCanChange(FileSystemRights rights)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Linux has other rights.");

        // Arrange
        SetWindowsRights(_folder, "S-1-5-11", rights);

        // Act
        var warning = await GetWarningAsync();

        // Assert
        Assert.StartsWith($"Every user of this computer can change the files in {_folder}.", warning);
        Assert.Contains("Whoever changes them decides which services Warden starts and stops.", warning);
    }

    // [B]OUNDARY: C:\Program Files has rights that only apply to the files in it, and they are saved in a general form
    [Theory]
    [InlineData("GR", "read")]
    [InlineData("GW", "change")]
    [InlineData("GA", "change")]
    [SupportedOSPlatform("windows")]
    public async Task StartAsync_Warns_WhenRightsOnlyApplyToTheFiles(string rights, string access)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Linux has other rights.");

        // Arrange
        using var user = WindowsIdentity.GetCurrent();
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm($"D:P(A;OICI;FA;;;{user.User})(A;OICIIO;{rights};;;BU)", AccessControlSections.Access);
        Directory.CreateDirectory(_folder);
        new DirectoryInfo(_folder).SetAccessControl(security);

        // Act & Assert
        Assert.StartsWith($"Every user of this computer can {access} the files", await GetWarningAsync());
    }

    // [C]ROSS-CHECK: An administrator may give an own group access on purpose. A forbidden access is no access.
    [Theory]
    [InlineData("S-1-5-21-1-2-3-1001", AccessControlType.Allow, FileSystemRights.Modify)]
    [InlineData("S-1-5-32-545", AccessControlType.Deny, FileSystemRights.TakeOwnership)]
    [SupportedOSPlatform("windows")]
    public async Task StartAsync_DoesNotWarn_WhenOnlyChosenWindowsAccountsHaveAccess(string account, AccessControlType type, FileSystemRights rights)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Linux has other rights.");

        // Arrange
        SetWindowsRights(_folder, account, rights, type);

        // Act & Assert
        Assert.Null(await GetWarningAsync());
    }

    // [R]IGHT: On Linux, all other users have own rights. The group is a choice of the administrator.
    [Theory]
    [InlineData("755", "read")]
    [InlineData("701", "read")] // The names of the files are known.
    [InlineData("757", "change")]
    [InlineData("750", null)]
    [InlineData("770", null)]
    [InlineData("700", null)]
    [UnsupportedOSPlatform("windows")]
    public async Task StartAsync_Warns_WhenAllLinuxUsersHaveAccess(string mode, string? access)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has other rights.");

        // Arrange
        Directory.CreateDirectory(_folder);
        File.SetUnixFileMode(_folder, (UnixFileMode)Convert.ToInt32(mode, 8));

        // Act
        var warning = await GetWarningAsync();

        // Assert
        if (access is null)
        {
            Assert.Null(warning);
            return;
        }

        Assert.StartsWith($"Every user of this computer can {access} the files in {_folder}.", warning);
        Assert.EndsWith($"Protect the folder with: chmod 700 \"{_folder}\"", warning);
    }

    // [B]OUNDARY: At the first start, the folder does not exist yet. On Linux, it is protected from the beginning.
    [Fact]
    public async Task StartAsync_CreatesFolder()
    {
        // Act
        var warning = await GetWarningAsync();

        // Assert
        Assert.True(Directory.Exists(_folder));
        if (OperatingSystem.IsWindows())
            return; // It has the rights of the folder above it.

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_folder));
        Assert.Null(warning);
    }

    // [E]RROR: The monitoring is more important than this check
    [Fact]
    public async Task StartAsync_OnlyWarns_WhenRightsCannotBeRead()
    {
        // Arrange: There is a file instead of the folder.
        await File.WriteAllTextAsync(_folder, "");

        // Act & Assert
        Assert.StartsWith($"Warden cannot check who can open the folder {_folder} (", await GetWarningAsync());
    }
}
