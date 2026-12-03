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
    private readonly string _path;
    private readonly CapturingLogger<CheckpointFile> _logger = new();
    private readonly CheckpointFile _sut;

    public CheckpointFileTests()
    {
        _path = Path.Combine(_folder, "data", "checkpoint.json"); // This folder does not exist yet.
        _sut = new CheckpointFile(_path, _logger);
    }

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

    private Task<SavedState?> LoadAsync() => _sut.LoadAsync(CancellationToken.None);

    private void Write(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, content);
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
        await _sut.SaveAsync(new SavedState(Noon, new Dictionary<string, SavedPair>()));

        // Assert
        Assert.Empty((await LoadAsync())!.Pairs);
        Assert.Equal(["checkpoint.json"], Directory.GetFiles(Path.GetDirectoryName(_path)!).Select(Path.GetFileName));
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
        Write(content);
        var newPath = Path.Combine(Path.GetDirectoryName(_path)!, "checkpoint.damaged.json");
        File.WriteAllText(newPath, "old");

        // Act
        var state = await LoadAsync();

        // Assert
        Assert.Null(state);
        Assert.Equal((false, content), (File.Exists(_path), File.ReadAllText(newPath)));
        var error = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Error, error.Level);
        Assert.StartsWith($"{_path} is damaged (", error.Message);
        Assert.EndsWith($"The file may contain emails that have not been sent yet. It is now called {newPath}.", error.Message);
    }

    // [R]IGHT: If the state is out of date and cannot be replaced, it is deleted. Then, Warden begins from the start.
    // If Warden may not even create the folder, there is nothing to delete, so this is no error.
    [Fact]
    public async Task DeleteAsync_DeletesState_IfThereIsOne()
    {
        // Arrange
        await _sut.DeleteAsync(); // The folder does not exist yet.
        await _sut.SaveAsync(CreateState());

        // Act
        await _sut.DeleteAsync();
        await _sut.DeleteAsync();

        // Assert
        Assert.Null(await LoadAsync());
        Assert.Empty(_logger.Entries);
    }

    // [E]RROR: On Windows, the file cannot be replaced while another program reads it. Afterwards, it works again.
    [Fact]
    public async Task SaveAsync_Works_AfterAnotherProgramHasReadTheFile()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "On other systems, files can always be replaced.");

        // Arrange
        await _sut.SaveAsync(CreateState());
        var newState = new SavedState(Noon, new Dictionary<string, SavedPair>());

        // Act & Assert
        using (new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _sut.SaveAsync(newState));

        await _sut.SaveAsync(newState);
        Assert.Empty((await LoadAsync())!.Pairs);
    }

    // [R]IGHT: A file of a newer version can contain more values. Someone may return to the old version after an update.
    [Fact]
    public async Task LoadAsync_IgnoresUnknownValues()
    {
        // Arrange
        Write(Content.Replace("\"savedAt\"", "\"newValue\":1,\"savedAt\""));

        // Act & Assert
        Assert.Equivalent(CreateState(), await LoadAsync(), strict: true);
    }

    // [E]RROR: If the state cannot be saved, the old one is kept, and the next attempt works
    [Fact]
    public async Task SaveAsync_KeepsOldState_AfterAnError()
    {
        // Arrange: A folder with this name prevents that the new file can be created
        await _sut.SaveAsync(CreateState());
        Directory.CreateDirectory(_path + ".tmp");
        var newState = new SavedState(Noon, new Dictionary<string, SavedPair>());

        // Act & Assert
        await Assert.ThrowsAnyAsync<Exception>(() => _sut.SaveAsync(newState));
        Assert.Equal(2, (await LoadAsync())!.Pairs.Count);

        Directory.Delete(_path + ".tmp");
        await _sut.SaveAsync(newState);
        Assert.Empty((await LoadAsync())!.Pairs);
    }
}
