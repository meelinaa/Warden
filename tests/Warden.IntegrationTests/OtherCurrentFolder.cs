namespace Warden.IntegrationTests;

/// <summary>
/// Changes the current folder, because it is also different for a Windows service (C:\Windows\System32).
/// In tests, it would be the folder of the app, so a wrong relative path would not be noticed.
/// The tests run one after another, so this does not affect others.
/// </summary>
public sealed class OtherCurrentFolder : IDisposable
{
    private readonly string _originalFolder = Directory.GetCurrentDirectory();
    private readonly string _folder = Directory.CreateTempSubdirectory("warden-test-").FullName;

    public OtherCurrentFolder() => Directory.SetCurrentDirectory(_folder);

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_originalFolder);
        Directory.Delete(_folder, recursive: true);
    }
}
