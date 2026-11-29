using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warden.Application.Configuration;
using Warden.Infrastructure.Maintenance;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Infrastructure.Maintenance;

public sealed class MaintenanceFileTests : IDisposable
{
    private static readonly TimeSpan StablePeriod = TimeSpan.FromSeconds(2);

    private readonly string _folder = Directory.CreateTempSubdirectory("warden-test-").FullName;
    private readonly string _path;
    private readonly ObservableTimeProvider _time = new(new DateTimeOffset(2026, 11, 29, 18, 0, 0, TimeSpan.Zero));
    private readonly CapturingLogger<MaintenanceFile> _logger = new();
    private readonly MaintenanceFile _sut;

    public MaintenanceFileTests()
    {
        var settings = new MonitorSettings { MonitorPairs = [new MonitorPairConfig { Name = "Shop" }, new MonitorPairConfig { Name = "Order Service" }] };
        _path = Path.Combine(_folder, "maintenance.txt");
        _sut = new MaintenanceFile(_path, Options.Create(settings), _logger, _time);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private Task<bool> IsActiveAsync(string pairName = "Shop") => _sut.IsActiveAsync(pairName, CancellationToken.None);

    /// <summary>
    /// Changes the file and waits until the change counts.
    /// </summary>
    private async Task ChangeFileAsync(Action change)
    {
        change();
        var check = IsActiveAsync();
        _time.Advance(StablePeriod);
        await check.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // [R]IGHT: Normally, there is no file, so no pair is in maintenance. The first check does not have to wait.
    [Fact]
    public async Task IsActiveAsync_IsFalse_WithoutFile()
    {
        // Act
        var check = IsActiveAsync();

        // Assert
        Assert.True(check.IsCompletedSuccessfully);
        Assert.False(await check);
        Assert.Empty(_logger.Entries);
    }

    // [B]OUNDARY: Only the named pairs are in maintenance. Case and spaces at the beginning and end do not matter, comments are ignored.
    [Theory]
    [InlineData("Shop", true, false)]
    [InlineData("order service", false, true)]
    [InlineData("# Update, 29 November\r\n\r\n  SHOP  \r\n\tOrder Service\r\n", true, true)]
    [InlineData("# Shop\n#Order Service", false, false)]
    [InlineData("*", true, true)]
    [InlineData("#Shop\n *", true, true)]
    [InlineData("", false, false)]
    public async Task IsActiveAsync_ReadsNames(string content, bool expectedShop, bool expectedOrderService)
    {
        // Arrange
        File.WriteAllText(_path, content);

        // Act
        var result = (await IsActiveAsync("Shop"), await IsActiveAsync("Order Service"));

        // Assert
        Assert.Equal((expectedShop, expectedOrderService), result);
        Assert.Empty(_logger.Entries);
    }

    public static TheoryData<Encoding> Encodings => [new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), Encoding.UTF8, Encoding.Unicode];

    // [B]OUNDARY: Editors and PowerShell use different encodings. "Shop" > maintenance.txt creates a UTF-16 file in Windows PowerShell.
    [Theory]
    [MemberData(nameof(Encodings), DisableDiscoveryEnumeration = true)]
    public async Task IsActiveAsync_DetectsEncoding(Encoding encoding)
    {
        // Arrange
        File.WriteAllText(_path, "Shop\r\n", encoding);

        // Act & Assert
        Assert.True(await IsActiveAsync());
    }

    // [R]IGHT: The maintenance can be started and ended while Warden is running
    [Fact]
    public async Task IsActiveAsync_FollowsChanges()
    {
        // Arrange
        Assert.False(await IsActiveAsync());

        // Act & Assert
        await ChangeFileAsync(() => File.WriteAllText(_path, "Shop"));
        Assert.Equal((true, false), (await IsActiveAsync(), await IsActiveAsync("Order Service")));

        await ChangeFileAsync(() => File.WriteAllText(_path, "Shop\nOrder Service"));
        Assert.Equal((true, true), (await IsActiveAsync(), await IsActiveAsync("Order Service")));

        await ChangeFileAsync(() => File.Delete(_path));
        Assert.Equal((false, false), (await IsActiveAsync(), await IsActiveAsync("Order Service")));
    }

    // [E]RROR: While a file is being saved, it can be empty or missing for a moment. The maintenance must not end because of this.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IsActiveAsync_IgnoresShortChange(bool isDeleted)
    {
        // Arrange
        File.WriteAllText(_path, "Shop");
        Assert.True(await IsActiveAsync());

        // Act: The file only has its content again just before the change would count
        if (isDeleted)
            File.Delete(_path);
        else
            File.WriteAllText(_path, "");

        var check = IsActiveAsync();
        _time.Advance(StablePeriod - TimeSpan.FromTicks(1));
        var completedTooEarly = check.IsCompleted;
        File.WriteAllText(_path, "Shop");
        _time.Advance(TimeSpan.FromTicks(1));

        // Assert
        Assert.False(completedTooEarly);
        Assert.True(await check.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    // [B]OUNDARY: If the file keeps changing, the last state remains. The check ends nevertheless, because it must not block a failover.
    [Fact]
    public async Task IsActiveAsync_KeepsState_WhileFileKeepsChanging()
    {
        // Arrange
        Assert.False(await IsActiveAsync());
        File.WriteAllText(_path, "S");

        // Act
        var check = IsActiveAsync();
        File.WriteAllText(_path, "Shop");
        _time.Advance(StablePeriod);

        // Assert
        Assert.False(await check.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, _time.Waits);
        Assert.Empty(_logger.Entries); // "S" is no pair, but it has never counted

        await ChangeFileAsync(() => { });
        Assert.True(await IsActiveAsync());
    }

    // [E]RROR: If the file cannot be read, the last state remains. The error is logged once, not with every check.
    [Theory]
    [InlineData("Shop", true)]
    [InlineData("", false)]
    public async Task IsActiveAsync_KeepsState_WhenFileCannotBeRead(string content, bool expected)
    {
        // Arrange: A folder with the same name cannot be read as a file
        File.WriteAllText(_path, content);
        Assert.Equal(expected, await IsActiveAsync());
        File.Delete(_path);
        Directory.CreateDirectory(_path);

        // Act
        var results = new List<bool>();
        for (var i = 0; i < 3; i++)
            results.Add(await IsActiveAsync());

        // Assert
        Assert.Equal([expected, expected, expected], results);
        var error = Assert.Single(_logger.Entries);
        Assert.Equal((LogLevel.Error, $"{_path} cannot be read. Until this is possible again, the maintenance mode does not change."),
            (error.Level, error.Message));
        Assert.NotNull(error.Exception);
    }

    // [E]RROR: After a start, there is no last state. The file exists, so someone is probably working on a service. Warden must not disturb this.
    [Fact]
    public async Task IsActiveAsync_IsTrueForAllPairs_WhenFileCannotBeReadAfterStart()
    {
        // Arrange
        Directory.CreateDirectory(_path);

        // Act & Assert
        Assert.Equal((true, true), (await IsActiveAsync(), await IsActiveAsync("Order Service")));
        Assert.Equal($"{_path} cannot be read. Until this is possible, all pairs are in maintenance mode.", Assert.Single(_logger.Entries).Message);

        // As soon as the file can be read, it counts at once.
        Directory.Delete(_path);
        File.WriteAllText(_path, "Shop");
        Assert.Equal((true, false), (await IsActiveAsync(), await IsActiveAsync("Order Service")));
    }

    // [E]RROR: After a typo, Warden would still start and stop the services. This must not go unnoticed.
    [Fact]
    public async Task IsActiveAsync_LogsUnknownPair()
    {
        // Arrange
        File.WriteAllText(_path, "Shpo\nshop\n*");

        // Act
        await IsActiveAsync();
        await IsActiveAsync();

        // Assert
        var warning = Assert.Single(_logger.Entries);
        Assert.Equal((LogLevel.Warning, $"{_path} contains the name 'Shpo', but there is no such pair."), (warning.Level, warning.Message));
    }

    // [C]ROSS-CHECK: All pairs use the same file at the same time. A change counts for all of them after the same wait.
    [Fact]
    public async Task IsActiveAsync_CanBeUsedByAllPairsAtTheSameTime()
    {
        // Arrange
        Assert.False(await IsActiveAsync());
        File.WriteAllText(_path, "*");

        // Act
        var checks = Enumerable.Range(0, 20).Select(i => Task.Run(() => IsActiveAsync($"Pair {i}"))).ToList();
        await Wait.UntilAsync(() => _time.Waits == 1);
        _time.Advance(StablePeriod);
        var results = await Task.WhenAll(checks).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.All(results, Assert.True);
        Assert.Equal(1, _time.Waits);
    }

    // [E]RROR: When Warden is stopped, it must not wait for a change
    [Fact]
    public async Task IsActiveAsync_CanBeCancelled()
    {
        // Arrange
        Assert.False(await IsActiveAsync());
        File.WriteAllText(_path, "Shop");
        using var cts = new CancellationTokenSource();

        // Act
        var check = _sut.IsActiveAsync("Shop", cts.Token);
        cts.Cancel();

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.WaitAsync(TimeSpan.FromSeconds(5)));
        await ChangeFileAsync(() => { }); // The next check is not blocked
        Assert.True(await IsActiveAsync());
    }
}
