using Microsoft.Extensions.Logging;
using Warden.Application.Storage;
using Warden.Domain.StateMachine;
using Warden.Infrastructure.Storage;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Infrastructure.Storage;

public sealed class HistoryFileTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("warden-test-").FullName;
    private readonly string _path;
    private readonly CapturingLogger<HistoryFile> _logger = new();
    private readonly HistoryFile _sut;

    public HistoryFileTests()
    {
        _path = Path.Combine(_folder, "data", "history.jsonl"); // This folder does not exist yet.
        _sut = new HistoryFile(_path, _logger);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static HistoryEntry CreateEntry(int number)
        => new("Shop", DateTimeOffset.UnixEpoch.AddSeconds(number), PairState.Healthy, PairState.Degraded, $"Reason {number}");

    private Task<IReadOnlyList<HistoryEntry>> LoadAsync() => _sut.LoadAsync(CancellationToken.None);

    /// <summary>
    /// Returns so many entries that some of them are written before the error occurs.
    /// </summary>
    private static IEnumerable<HistoryEntry> CreateEntriesWithError()
    {
        for (var number = 1000; number < 3000; number++)
            yield return CreateEntry(number);

        throw new IOException("disk full");
    }

    // [B]OUNDARY: At the first start, there is no file yet
    [Fact]
    public async Task LoadAsync_ReturnsNothing_WithoutFile()
    {
        // Act & Assert
        Assert.Empty(await LoadAsync());
        Assert.Empty(_logger.Entries);
    }

    // [R]IGHT: New entries are added at the end
    [Fact]
    public async Task AppendAsync_AddsEntries()
    {
        // Act
        await _sut.AppendAsync([CreateEntry(1), CreateEntry(2)]);
        await _sut.AppendAsync([CreateEntry(3)]);

        // Assert
        Assert.Equal([CreateEntry(1), CreateEntry(2), CreateEntry(3)], await LoadAsync());
        Assert.Equal(3, File.ReadAllLines(_path).Length);
    }

    // [C]ROSS-CHECK: Every line contains one entry, and people can read it. After an update, old files must still be readable.
    [Fact]
    public async Task File_HasAFixedFormat()
    {
        // Arrange
        const string Line = """{"pair":"Shop","time":"2026-11-30T12:00:05+00:00","from":"Degraded","to":"FallbackActive","reason":"Zugriff für \"Dienst\" verweigert"}""";
        var entry = new HistoryEntry("Shop", new DateTimeOffset(2026, 11, 30, 12, 0, 5, TimeSpan.Zero), PairState.Degraded, PairState.FallbackActive,
            "Zugriff für \"Dienst\" verweigert");

        // Act
        await _sut.AppendAsync([entry, entry]);

        // Assert
        Assert.Equal($"{Line}\n{Line}\n", File.ReadAllText(_path));
        Assert.Equal([entry, entry], await LoadAsync());
    }

    // [E]RROR: Damaged lines are left out, but the others can still be read
    [Fact]
    public async Task LoadAsync_LeavesOutDamagedLines()
    {
        // Arrange
        await _sut.AppendAsync([CreateEntry(1)]);
        var valid = File.ReadAllText(_path);
        string[] damaged =
        [
            "no JSON",
            valid[..^10],
            "null",
            valid.Replace("\"Shop\"", "null"),
            valid.Replace("\"pair\":\"Shop\",", ""),
            valid.Replace("\"Healthy\"", "\"Unknown\""),
            valid.Replace("\"Healthy\"", "1")
        ];
        File.WriteAllText(_path, $"{string.Join('\n', damaged.Select(line => line.Trim()))}\n\n{valid}");

        // Act
        var entries = await LoadAsync();

        // Assert
        Assert.Equal([CreateEntry(1)], entries);
        var warning = Assert.Single(_logger.Entries);
        Assert.Equal((LogLevel.Warning, $"{_path} contains damaged lines. They are left out: 7"), (warning.Level, warning.Message));
    }

    // [E]RROR: If the computer fails while a line is being written, this line is lost, but not the next one
    [Fact]
    public async Task AppendAsync_BeginsANewLine_AfterAnIncompleteOne()
    {
        // Arrange
        await _sut.AppendAsync([CreateEntry(1), CreateEntry(2)]);
        File.WriteAllText(_path, File.ReadAllText(_path)[..^15]);

        // Act
        await _sut.AppendAsync([CreateEntry(3)]);
        await _sut.AppendAsync([CreateEntry(4)]);

        // Assert
        Assert.Equal([CreateEntry(1), CreateEntry(3), CreateEntry(4)], await LoadAsync());
    }

    // [E]RROR: If the disk is full, the file stays as it is. Otherwise, the next attempt would save some entries twice.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AppendAsync_ChangesNothing_AfterAnError(bool isLastLineIncomplete)
    {
        // Arrange
        await _sut.AppendAsync([CreateEntry(1)]);
        if (isLastLineIncomplete)
            File.AppendAllText(_path, "{\"pair\":");
        var contentBefore = File.ReadAllText(_path);

        // Act
        var error = await Record.ExceptionAsync(() => _sut.AppendAsync(CreateEntriesWithError()));

        // Assert
        Assert.Equal("disk full", error?.Message);
        Assert.Equal(contentBefore, File.ReadAllText(_path));
    }

    // [R]IGHT: All entries can be replaced. If this fails, the old ones are kept, and the next attempt works.
    [Fact]
    public async Task ReplaceAsync_ReplacesEverythingOrNothing()
    {
        // Arrange
        await _sut.AppendAsync([CreateEntry(1), CreateEntry(2)]);

        // Act & Assert
        await Assert.ThrowsAsync<IOException>(() => _sut.ReplaceAsync(CreateEntriesWithError()));
        Assert.Equal([CreateEntry(1), CreateEntry(2)], await LoadAsync());

        await _sut.ReplaceAsync([CreateEntry(2)]);
        await _sut.AppendAsync([CreateEntry(3)]);
        Assert.Equal([CreateEntry(2), CreateEntry(3)], await LoadAsync());
        Assert.Equal(["history.jsonl"], Directory.GetFiles(Path.GetDirectoryName(_path)!).Select(Path.GetFileName));
    }

    // [R]IGHT: Another program may read the file at the same time, for example an editor
    [Fact]
    public async Task AppendAsync_Works_WhileSomeoneReadsTheFile()
    {
        // Arrange
        await _sut.AppendAsync([CreateEntry(1)]);
        using var reader = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        // Act
        await _sut.AppendAsync([CreateEntry(2)]);

        // Assert
        Assert.Equal([CreateEntry(1), CreateEntry(2)], await LoadAsync());
    }
}
