using Microsoft.Extensions.Logging;
using Warden.Application.Notifications;
using Warden.Application.Storage;
using Warden.Domain.StateMachine;
using Warden.Infrastructure.Storage;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Infrastructure.Storage;

public sealed class CheckpointFileTests : IDisposable
{
    /// <summary>
    /// Contains every setting. Line breaks and indentation are only here, so that it is easier to read.
    /// </summary>
    private const string Content = """
        {"savedAt":"2026-11-30T12:00:00+00:00","pairs":{
        "Shop":{"checkpoint":{"state":"FallbackActive","stateChangedAt":"2026-11-30T10:30:00+00:00",
        "targets":"Container main, None","maintenanceReportedAt":null,"isMainStartedByWarden":true,
        "isRecoveryFailureReported":true,"isFallbackFailureReported":false,"isFallbackStopFailureReported":true},
        "unsentEmails":[{"subject":"RECOVERY FAILED","text":"Größe: 5","createdAt":"2026-11-30T11:00:00+00:00"}]},
        "Payment":{"checkpoint":null,"unsentEmails":[]}}}
        """;

    private static readonly DateTimeOffset Noon = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    private readonly string _folder = Directory.CreateTempSubdirectory("warden-test-").FullName;
    private readonly string _dataFolder;
    private readonly string _path;
    private readonly string _newPath;
    private readonly string _damagedPath;
    private readonly CapturingLogger<CheckpointFile> _logger = new();
    private readonly CheckpointFile _sut;

    public CheckpointFileTests()
    {
        _dataFolder = Path.Combine(_folder, "data"); // This folder does not exist yet.
        _path = Path.Combine(_dataFolder, "checkpoint.json");
        _newPath = Path.Combine(_dataFolder, "checkpoint.new.json");
        _damagedPath = Path.Combine(_dataFolder, "checkpoint.damaged.json");
        _sut = new CheckpointFile(_path, _logger);
    }

    /// <summary>
    /// The names of all files in the data folder.
    /// </summary>
    private IEnumerable<string?> Files => Directory.GetFiles(_dataFolder).Select(Path.GetFileName).Order();

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static SavedState CreateState() => new(Noon, new Dictionary<string, SavedPair>
    {
        ["Shop"] = new(
            new PairCheckpoint(PairState.FallbackActive, Noon - TimeSpan.FromHours(1.5))
            {
                Targets = "Container main, None",
                IsMainStartedByWarden = true,
                IsRecoveryFailureReported = true,
                IsFallbackStopFailureReported = true
            },
            [new UnsentEmail("RECOVERY FAILED", "Größe: 5", Noon - TimeSpan.FromHours(1))]),
        ["Payment"] = new(null, [])
    });

    private static SavedState CreateEmptyState() => new(Noon, new Dictionary<string, SavedPair>());

    private Task<SavedState?> LoadAsync() => _sut.LoadAsync(CancellationToken.None);

    private void Write(string path, string content)
    {
        Directory.CreateDirectory(_dataFolder);
        File.WriteAllText(path, content);
    }

    /// <summary>
    /// Opens the file like another program. As long as it is open, Windows does not allow to replace it, no matter what the program shares.
    /// </summary>
    private static FileStream Block(string path, FileShare share = FileShare.ReadWrite | FileShare.Delete)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "On other systems, files can always be replaced.");
        return new FileStream(path, FileMode.Open, FileAccess.Read, share);
    }

    // [B]OUNDARY: At the first start, there is no file yet
    [Fact]
    public async Task LoadAsync_ReturnsNull_WithoutFile()
    {
        // Act & Assert
        Assert.Null(await LoadAsync());
    }

    // [C]ROSS-CHECK: After an update, old files must still be readable. Otherwise, Warden would repeat its alerts.
    [Fact]
    public async Task File_HasAFixedFormat()
    {
        // Act
        await _sut.SaveAsync(CreateState());

        // Assert
        Assert.Equal(Content.ReplaceLineEndings(""), File.ReadAllText(_path));
        Assert.Equivalent(CreateState(), await LoadAsync(), strict: true);
    }

    // [R]IGHT: Only the last state is kept
    [Fact]
    public async Task SaveAsync_ReplacesTheOldState()
    {
        // Act
        await _sut.SaveAsync(CreateState());
        await _sut.SaveAsync(CreateEmptyState());

        // Assert
        Assert.Empty((await LoadAsync())!.Pairs);
        Assert.Equal(["checkpoint.json"], Files);
    }

    // [E]RROR: With wrong values, Warden could hide an outage, so it begins from the start. The damaged file is kept,
    // because it may contain unsent emails.
    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""{"savedAt":"2026-11-30T12:00:00+00:00"}""")]
    [InlineData("""{"savedAt":"2026-11-30T12:00:00+00:00","pairs":null}""")]
    [InlineData("""{"savedAt":"2026-11-30T12:00:00+00:00","pairs":{"Shop":null}}""")]
    [InlineData("""{"savedAt":"2026-11-30T12:00:00+00:00","pairs":{"Shop":{"checkpoint":null,"unsentEmails":[null]}}}""")]
    [InlineData("""{"savedAt":"2026-11-30T12:00:00+00:00","pairs":{"Shop":{"checkpoint":null}}}""")]
    [InlineData("""{"savedAt":"2026-11-30T12:00:00+00:00","pairs":{"Shop":{"checkpoint":{"stateChangedAt":"2026-11-30T12:00:00+00:00"},"unsentEmails":[]}}}""")]
    [InlineData("""{"savedAt":"2026-11-30T12:00:00+00:00","pairs":{"Shop":{"checkpoint":{"state":"Unknown","stateChangedAt":"2026-11-30T12:00:00+00:00"},"unsentEmails":[]}}}""")]
    [InlineData("""{"savedAt":"2026-11-30T12:00:00+00:00","pairs":{"Shop":{"checkpoint":{"state":4,"stateChangedAt":"2026-11-30T12:00:00+00:00"},"unsentEmails":[]}}}""")]
    public async Task LoadAsync_RenamesDamagedFile(string content)
    {
        // Arrange: There is already an older damaged file
        Write(_path, content);
        Write(_damagedPath, "old");

        // Act
        var state = await LoadAsync();

        // Assert
        Assert.Null(state);
        Assert.Equal(["checkpoint.damaged.json"], Files);
        Assert.Equal(content, File.ReadAllText(_damagedPath));
        var error = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Error, error.Level);
        Assert.StartsWith($"{_path} is damaged (", error.Message);
        Assert.EndsWith($"The file may contain emails that have not been sent yet. It is now called {_damagedPath}.", error.Message);
    }

    // [E]RROR: If the new file is damaged, the old one must not be used instead. It can be out of date, so it could hide an outage.
    [Fact]
    public async Task LoadAsync_DoesNotUseOldFile_WhenTheNewOneIsDamaged()
    {
        // Arrange
        await _sut.SaveAsync(CreateState());
        Write(_newPath, "{");

        // Act & Assert
        Assert.Null(await LoadAsync());
        Assert.Null(await LoadAsync());
        Assert.Equal(["checkpoint.damaged.json"], Files);
        Assert.Equal("{", File.ReadAllText(_damagedPath));
        Assert.StartsWith($"{_newPath} is damaged (", Assert.Single(_logger.Entries).Message);
    }

    // [E]RROR: The old file must not be used by the next attempt either, not even if it cannot be deleted at first
    [Fact]
    public async Task LoadAsync_DoesNotUseOldFile_WhenItCannotBeDeleted()
    {
        // Arrange
        await _sut.SaveAsync(CreateState());
        Write(_newPath, "{");

        // Act & Assert
        using (Block(_path, FileShare.Read))
        {
            await Assert.ThrowsAsync<IOException>(LoadAsync);
            await Assert.ThrowsAsync<IOException>(LoadAsync);
        }

        Assert.Null(await LoadAsync());
        Assert.Equal(["checkpoint.damaged.json"], Files);
    }

    // [C]ROSS-CHECK: Warden can crash before the new file has replaced the old one. The new one always contains the newest state.
    [Fact]
    public async Task LoadAsync_PrefersNewFile()
    {
        // Arrange
        Write(_path, "old");
        Write(_newPath, Content);

        // Act & Assert
        Assert.Equivalent(CreateState(), await LoadAsync(), strict: true);

        await _sut.SaveAsync(CreateEmptyState());
        Assert.Empty((await LoadAsync())!.Pairs);
        Assert.Equal(["checkpoint.json"], Files);
    }

    // [R]IGHT: If the state is out of date and cannot be replaced, it is deleted. Then, Warden begins from the start.
    // If Warden may not even create the folder, there is nothing to delete, so this is no error.
    [Fact]
    public async Task DeleteAsync_DeletesState_IfThereIsOne()
    {
        // Arrange
        await _sut.DeleteAsync(); // The folder does not exist yet.
        await _sut.SaveAsync(CreateState());
        Write(_newPath, Content);

        // Act
        await _sut.DeleteAsync();
        await _sut.DeleteAsync();

        // Assert
        Assert.Empty(Files);
        Assert.Null(await LoadAsync());
        Assert.Empty(_logger.Entries);
    }

    // [E]RROR: If the old file cannot be deleted, the new one must be kept. Otherwise, the old one would be used again.
    [Fact]
    public async Task DeleteAsync_KeepsNewFile_WhenTheOldOneCannotBeDeleted()
    {
        // Arrange
        await _sut.SaveAsync(CreateState());
        Write(_newPath, """{"savedAt":"2026-11-30T12:00:00+00:00","pairs":{}}""");

        // Act
        using (Block(_path, FileShare.Read))
            await Assert.ThrowsAsync<IOException>(_sut.DeleteAsync);

        // Assert
        Assert.Empty((await LoadAsync())!.Pairs);
    }

    // [E]RROR: Another program can read the file for a long time, for example a backup. On Windows, it cannot be replaced until then.
    // The new state must still be saved. Otherwise, the old one could hide an outage after a restart. Later, there is only one file again.
    [Theory]
    [InlineData(FileShare.None)]
    [InlineData(FileShare.Read)]
    [InlineData(FileShare.ReadWrite | FileShare.Delete)]
    public async Task SaveAsync_AlsoWorks_WhileAnotherProgramReadsTheFile(FileShare share)
    {
        // Arrange
        await _sut.SaveAsync(CreateEmptyState());

        // Act & Assert
        using (Block(_path, share))
        {
            await _sut.SaveAsync(CreateEmptyState());
            await _sut.SaveAsync(CreateState());
            Assert.Equal(["checkpoint.json", "checkpoint.new.json"], Files);
            Assert.Equivalent(CreateState(), await LoadAsync(), strict: true);
        }

        await _sut.SaveAsync(CreateEmptyState());
        Assert.Empty((await LoadAsync())!.Pairs);
        Assert.Equal(["checkpoint.json"], Files);
    }

    // [E]RROR: The same applies if the old file cannot be replaced for another reason. Here, a folder has its name, which also works on Linux.
    [Fact]
    public async Task SaveAsync_AlsoWorks_WhenTheOldFileCannotBeReplaced()
    {
        // Arrange
        Directory.CreateDirectory(_path);

        // Act
        await _sut.SaveAsync(CreateEmptyState());
        await _sut.SaveAsync(CreateState());

        // Assert
        Assert.Equivalent(CreateState(), await LoadAsync(), strict: true);
    }

    // [R]IGHT: A file of a newer version can contain more values. Someone may return to the old version after an update.
    [Fact]
    public async Task LoadAsync_IgnoresUnknownValues()
    {
        // Arrange
        Write(_path, Content.Replace("\"savedAt\"", "\"newValue\":1,\"savedAt\""));

        // Act & Assert
        Assert.Equivalent(CreateState(), await LoadAsync(), strict: true);
    }

    // [E]RROR: If the state cannot be saved, the old one is kept, and the next attempt works
    [Fact]
    public async Task SaveAsync_KeepsOldState_AfterAnError()
    {
        // Arrange: A folder with this name prevents that the new file can be created
        await _sut.SaveAsync(CreateState());
        Directory.CreateDirectory(_newPath + ".tmp");

        // Act & Assert
        await Assert.ThrowsAnyAsync<Exception>(() => _sut.SaveAsync(CreateEmptyState()));
        Assert.Equal(2, (await LoadAsync())!.Pairs.Count);

        Directory.Delete(_newPath + ".tmp");
        await _sut.SaveAsync(CreateEmptyState());
        Assert.Empty((await LoadAsync())!.Pairs);
    }
}
