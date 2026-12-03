using System.Text.Json;
using Warden.Application.Notifications;
using Warden.Application.Storage;
using Warden.Domain.StateMachine;
using Warden.Infrastructure.Storage;

namespace Warden.Tests.Infrastructure.Storage;

public sealed class CheckpointFileTests : IDisposable
{
    /// <summary>
    /// Contains every setting. Line breaks and indentation are only here, so that it is easier to read.
    /// </summary>
    private const string Content = """
        {"savedAt":"2026-11-30T12:00:00+00:00","pairs":{
        "Shop":{"checkpoint":{"state":"FallbackActive","stateChangedAt":"2026-11-30T10:30:00+00:00",
        "isRecoveryFailureReported":true,"isFallbackFailureReported":false,"isFallbackStopFailureReported":true},
        "unsentEmails":[{"subject":"RECOVERY FAILED","text":"Größe: 5","createdAt":"2026-11-30T11:00:00+00:00"}]},
        "Payment":{"checkpoint":null,"unsentEmails":[]}}}
        """;

    private static readonly DateTimeOffset Noon = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    private readonly string _folder = Directory.CreateTempSubdirectory("warden-test-").FullName;
    private readonly string _path;
    private readonly CheckpointFile _sut;

    public CheckpointFileTests()
    {
        _path = Path.Combine(_folder, "data", "checkpoint.json"); // This folder does not exist yet.
        _sut = new CheckpointFile(_path);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static SavedState CreateState() => new(Noon, new Dictionary<string, SavedPair>
    {
        ["Shop"] = new(
            new PairCheckpoint(PairState.FallbackActive, Noon - TimeSpan.FromHours(1.5)) { IsRecoveryFailureReported = true, IsFallbackStopFailureReported = true },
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

    // [E]RROR: A damaged file is reported. With wrong values, Warden could hide an outage.
    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"savedAt":"2026-11-30T12:00:00+00:00"}""")]
    [InlineData("""{"savedAt":"2026-11-30T12:00:00+00:00","pairs":null}""")]
    [InlineData("""{"savedAt":"2026-11-30T12:00:00+00:00","pairs":{"Shop":{"checkpoint":null}}}""")]
    [InlineData("""{"savedAt":"2026-11-30T12:00:00+00:00","pairs":{"Shop":{"checkpoint":{"stateChangedAt":"2026-11-30T12:00:00+00:00"},"unsentEmails":[]}}}""")]
    [InlineData("""{"savedAt":"2026-11-30T12:00:00+00:00","pairs":{"Shop":{"checkpoint":{"state":"Unknown","stateChangedAt":"2026-11-30T12:00:00+00:00"},"unsentEmails":[]}}}""")]
    [InlineData("""{"savedAt":"2026-11-30T12:00:00+00:00","pairs":{"Shop":{"checkpoint":{"state":4,"stateChangedAt":"2026-11-30T12:00:00+00:00"},"unsentEmails":[]}}}""")]
    public async Task LoadAsync_Throws_WhenFileIsDamaged(string content)
    {
        // Arrange
        Write(content);

        // Act & Assert
        await Assert.ThrowsAsync<JsonException>(LoadAsync);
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
