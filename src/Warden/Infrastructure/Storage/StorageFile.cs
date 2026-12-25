using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Warden.Infrastructure.Storage;

/// <summary>
/// What all files have in common in which Warden saves its data.
/// </summary>
internal static class StorageFile
{
    /// <summary>
    /// People can read the files as well, so they contain the names of the states, and special characters are not escaped.
    /// If a value is missing, for example because a file was changed by hand, reading it fails instead of using a wrong value.
    /// </summary>
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // Only unsafe in HTML
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    /// <summary>
    /// Replaces the whole content of a file. If Warden or the computer fails in the meantime, the old content is kept.
    /// </summary>
    public static async Task ReplaceAsync(string path, Func<Stream, Task> writeAsync)
    {
        CreateFolderOf(path);
        string temporaryPath = path + ".tmp";

        await using (FileStream stream = new(temporaryPath, FileMode.Create, FileAccess.Write))
        {
            await writeAsync(stream);
            stream.Flush(flushToDisk: true); // Otherwise, the new file could be empty after a power failure.
        }

        File.Move(temporaryPath, path, overwrite: true);
    }

    /// <summary>
    /// Creates the folder of a file if it does not exist yet.
    /// </summary>
    public static void CreateFolderOf(string path) => CreateFolder(Path.GetDirectoryName(Path.GetFullPath(path))!);

    /// <summary>
    /// Creates a folder if it does not exist yet. On Linux, only the account of Warden can open it. On Windows, it has the rights
    /// of the folder above it, and scripts/warden.ps1 protects it. <see cref="DataFolderCheck"/> warns if it is not protected.
    /// </summary>
    public static void CreateFolder(string folder)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(folder);
        else
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
