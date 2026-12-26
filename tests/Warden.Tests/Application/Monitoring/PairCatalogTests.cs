using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Application.Monitoring;

public class PairCatalogTests
{
    private readonly FakePairStore _store = new();
    private readonly FakePairMonitoring _monitoring = new();
    private readonly MonitorSettings _settings = new();
    private readonly StatusFeed _feed = new();
    private readonly CapturingLogger<PairCatalog> _logger = new();
    private readonly PairCatalog _sut;

    public PairCatalogTests()
    {
        _sut = new PairCatalog(_store, _monitoring, Options.Create(_settings), new MonitorSettingsValidator(isWindows: true), _feed, _logger);
    }

    private IEnumerable<string> Names => _sut.Pairs.Select(pair => pair.Name);

    private static MonitorPairConfig WindowsPair(string name, string serviceName) => new()
    {
        Name = name,
        Main = new MonitorTargetConfig { Type = "WindowsService", ServiceName = serviceName },
        Fallback = new MonitorTargetConfig { Type = "None" }
    };

    // [R]IGHT: The saved pairs are monitored
    [Fact]
    public async Task LoadAsync_UsesSavedPairs()
    {
        // Arrange
        _store.Pairs = [TestPairs.Ping("Shop"), TestPairs.Ping("Payment")];

        // Act
        await _sut.LoadAsync(CancellationToken.None);

        // Assert
        Assert.Equal(["Shop", "Payment"], Names);
        Assert.Equal(0, _store.Saves);
        Assert.Empty(_logger.Entries);
    }

    // [R]IGHT: After an update from a version without the dashboard, all pairs from appsettings.json are kept and saved
    [Fact]
    public async Task LoadAsync_TakesOverPairsFromSettings_WhenNoPairsAreSaved()
    {
        // Arrange
        _settings.MonitorPairs = [TestPairs.Ping("Shop")];

        // Act
        await _sut.LoadAsync(CancellationToken.None);

        // Assert
        Assert.Equal(["Shop"], Names);
        Assert.Equal(["Shop"], _store.Pairs!.Select(pair => pair.Name));
        var entry = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("The pairs from appsettings.json are now saved in pairs.json", entry.Message);
    }

    // [B]OUNDARY: Without any pairs, nothing is saved. The file is created with the first pair.
    [Fact]
    public async Task LoadAsync_SavesNothing_WithoutPairs()
    {
        // Act
        await _sut.LoadAsync(CancellationToken.None);

        // Assert
        Assert.Empty(_sut.Pairs);
        Assert.Null(_store.Pairs);
    }

    // [I]NVERSE: Once the pairs are saved, they are managed in the dashboard. Pairs in appsettings.json are ignored, and the log says so.
    [Fact]
    public async Task LoadAsync_IgnoresPairsInSettings_WhenPairsAreSaved()
    {
        // Arrange
        _store.Pairs = [TestPairs.Ping("Shop")];
        _settings.MonitorPairs = [TestPairs.Ping("Old")];

        // Act
        await _sut.LoadAsync(CancellationToken.None);

        // Assert
        Assert.Equal(["Shop"], Names);
        var entry = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("They are ignored", entry.Message);
    }

    // [E]RROR: A mistake in the saved pairs, for example after a change by hand, stops the start and names all mistakes
    [Fact]
    public async Task LoadAsync_Throws_WhenSavedPairsAreInvalid()
    {
        // Arrange
        _store.Pairs = [new MonitorPairConfig { Name = "Broken" }];

        // Act
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.LoadAsync(CancellationToken.None));

        // Assert
        Assert.StartsWith("pairs.json contains mistakes. Correct them while Warden is stopped:", error.Message);
        Assert.Contains("Pair 'Broken', Main: The type '' is unknown.", error.Message);
        Assert.Empty(_sut.Pairs);
    }

    // [E]RROR: A damaged file stops the start. Otherwise, Warden would run and monitor nothing.
    [Fact]
    public async Task LoadAsync_Throws_WhenSavedPairsCannotBeRead()
    {
        // Arrange
        var cause = new IOException("The file is damaged.");
        _store.LoadError = cause;

        // Act
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.LoadAsync(CancellationToken.None));

        // Assert
        Assert.StartsWith("pairs.json cannot be read (The file is damaged.). Correct it while Warden is stopped", error.Message);
        Assert.Same(cause, error.InnerException);
    }

    // [E]RROR: If the pairs from appsettings.json cannot be saved, they are monitored nevertheless
    [Fact]
    public async Task LoadAsync_KeepsPairsFromSettings_WhenTheyCannotBeSaved()
    {
        // Arrange
        _settings.MonitorPairs = [TestPairs.Ping("Shop")];
        _store.SaveError = new IOException("The disk is full.");

        // Act
        await _sut.LoadAsync(CancellationToken.None);

        // Assert
        Assert.Equal(["Shop"], Names);
        var entry = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Contains("cannot be saved in pairs.json (The disk is full.)", entry.Message);
    }

    // [R]IGHT: A new pair is saved and monitored at once. The dashboard is told about it.
    [Fact]
    public async Task AddAsync_SavesPair_AndStartsToMonitorIt()
    {
        // Arrange
        _store.Pairs = [TestPairs.Ping("Shop")];
        await _sut.LoadAsync(CancellationToken.None);
        var change = _feed.NextChange;

        // Act
        var errors = await _sut.AddAsync(TestPairs.Ping("Payment"), "admin");

        // Assert
        Assert.Empty(errors);
        Assert.Equal(["Shop", "Payment"], Names);
        Assert.Equal(["Shop", "Payment"], _store.Pairs!.Select(pair => pair.Name));
        Assert.Equal(["Payment"], _monitoring.Started);
        Assert.True(change.IsCompleted);
        Assert.Contains(_logger.Entries, entry => entry.Message == "Pair 'Payment' has been added by admin.");
    }

    // [E]RROR: A new pair is checked like all pairs when Warden starts. Names are unique regardless of upper and lower case.
    [Fact]
    public async Task AddAsync_RejectsPair_WithNameThatIsAlreadyUsed()
    {
        // Arrange
        _store.Pairs = [TestPairs.Ping("Shop")];
        await _sut.LoadAsync(CancellationToken.None);

        // Act
        var errors = await _sut.AddAsync(TestPairs.Ping("SHOP"), "admin");

        // Assert
        Assert.Equal(["The pair name 'Shop' is used 2 times. Each pair needs its own name. Upper and lower case do not matter."], errors);
        Assert.Equal(["Shop"], Names);
        Assert.Equal(0, _store.Saves);
        Assert.Empty(_monitoring.Started);
    }

    // [E]RROR: A service that another pair uses would be started and stopped for different reasons
    [Fact]
    public async Task AddAsync_RejectsPair_WithServiceOfAnotherPair()
    {
        // Arrange
        _store.Pairs = [WindowsPair("Shop", "Shop.Main")];
        await _sut.LoadAsync(CancellationToken.None);

        // Act
        var errors = await _sut.AddAsync(WindowsPair("Other", "shop.main"), "admin");

        // Assert
        Assert.Contains("'Shop.Main' is used more than once (Pair 'Shop', Main and Pair 'Other', Main).", Assert.Single(errors));
        Assert.Empty(_monitoring.Started);
    }

    // [E]RROR: If the new pair cannot be saved, it is not monitored either. Otherwise, it would be lost after a restart.
    [Fact]
    public async Task AddAsync_ReturnsError_WhenPairCannotBeSaved()
    {
        // Arrange
        await _sut.LoadAsync(CancellationToken.None);
        _store.SaveError = new IOException("The disk is full.");

        // Act
        var errors = await _sut.AddAsync(TestPairs.Ping("Shop"), "admin");

        // Assert
        Assert.Equal(["The pairs cannot be saved (The disk is full.). Nothing has changed."], errors);
        Assert.Empty(_sut.Pairs);
        Assert.Empty(_monitoring.Started);
    }

    // [R]IGHT: A removed pair is saved first and then no longer monitored. The case of the name does not matter.
    [Fact]
    public async Task RemoveAsync_SavesChange_AndStopsMonitoring()
    {
        // Arrange
        _store.Pairs = [TestPairs.Ping("Shop"), TestPairs.Ping("Payment")];
        await _sut.LoadAsync(CancellationToken.None);

        // Act
        var errors = await _sut.RemoveAsync("shop", "admin");

        // Assert
        Assert.Empty(errors);
        Assert.Equal(["Payment"], Names);
        Assert.Equal(["Payment"], _store.Pairs!.Select(pair => pair.Name));
        Assert.Equal(["Shop"], _monitoring.Stopped);
        Assert.Contains(_logger.Entries, entry => entry.Message.StartsWith("Pair 'Shop' is removed by admin.", StringComparison.Ordinal));
    }

    // [R]IGHT: A running switch is completed before the monitoring ends. Until then, the pair is shown as being removed.
    // Other changes wait, so a new pair cannot use a service whose switch is still being completed.
    [Fact]
    public async Task RemoveAsync_ShowsPairAsBeingRemoved_AndOtherChangesWait()
    {
        // Arrange
        _store.Pairs = [TestPairs.Ping("Shop")];
        await _sut.LoadAsync(CancellationToken.None);
        var stopped = new TaskCompletionSource();
        _monitoring.StopCompleted = stopped.Task;

        // Act
        var removal = _sut.RemoveAsync("Shop", "admin");
        await Wait.UntilAsync(() => _sut.IsBeingRemoved("SHOP"));
        var addition = _sut.AddAsync(TestPairs.Ping("Shop"), "admin");
        var namesDuringRemoval = Names.ToList();
        var wasAddedDuringRemoval = addition.IsCompleted;
        stopped.SetResult();
        await removal;
        var errors = await addition;

        // Assert
        Assert.Equal(["Shop"], namesDuringRemoval);
        Assert.False(wasAddedDuringRemoval);
        Assert.False(_sut.IsBeingRemoved("Shop"));
        Assert.Empty(errors);
        Assert.Equal(["Shop"], _monitoring.Started);
    }

    // [B]OUNDARY: There is nothing to remove
    [Fact]
    public async Task RemoveAsync_ReturnsError_ForUnknownPair()
    {
        // Arrange
        await _sut.LoadAsync(CancellationToken.None);

        // Act
        var errors = await _sut.RemoveAsync("Shop", "admin");

        // Assert
        Assert.Equal(["There is no pair 'Shop'."], errors);
        Assert.Equal(0, _store.Saves);
    }

    // [E]RROR: If the removal cannot be saved, the pair is still monitored. Otherwise, it would come back after a restart.
    [Fact]
    public async Task RemoveAsync_ReturnsError_WhenChangeCannotBeSaved()
    {
        // Arrange
        _store.Pairs = [TestPairs.Ping("Shop")];
        await _sut.LoadAsync(CancellationToken.None);
        _store.SaveError = new IOException("Access denied.");

        // Act
        var errors = await _sut.RemoveAsync("Shop", "admin");

        // Assert
        Assert.Equal(["The pairs cannot be saved (Access denied.). Nothing has changed."], errors);
        Assert.Equal(["Shop"], Names);
        Assert.Empty(_monitoring.Stopped);
    }

    // [R]IGHT: The emails of a pair are saved and used at once, but the monitoring goes on without a break. The log does not
    // contain the addresses, because they belong to people.
    [Fact]
    public async Task ChangeEmailsAsync_SavesEmails_WithoutStoppingTheMonitoring()
    {
        // Arrange
        _store.Pairs = [TestPairs.Ping("Shop"), TestPairs.Ping("Payment")];
        await _sut.LoadAsync(CancellationToken.None);
        var before = _sut.Find("Shop")!;

        // Act
        var errors = await _sut.ChangeEmailsAsync("SHOP", new EmailChange(SendEmails: false, Add: ["ops@example.com", "dev@example.com"]), "admin");

        // Assert
        Assert.Empty(errors);
        var after = _sut.Find("Shop")!;
        Assert.False(after.SendEmails);
        Assert.Equal(["ops@example.com", "dev@example.com"], after.EmailRecipients);
        Assert.True(before.SendEmails); // The monitoring may still read the old settings.
        Assert.Empty(before.EmailRecipients);
        Assert.Equal(["Shop", "Payment"], Names);
        Assert.Equal((false, 2), (_store.Pairs![0].SendEmails, _store.Pairs[0].EmailRecipients.Count));
        Assert.Equal((0, 0), (_monitoring.Started.Count, _monitoring.Stopped.Count));
        var entry = Assert.Single(_logger.Entries);
        Assert.Equal("The emails of pair 'Shop' have been changed by admin: off, to 2 addresses in To.", entry.Message);
    }

    // [R]IGHT: Without own recipients, the alerts go to Smtp:ToEmail again. Upper and lower case of an address do not matter.
    [Fact]
    public async Task ChangeEmailsAsync_UsesDefaultAddress_WithoutRecipients()
    {
        // Arrange
        var pair = TestPairs.Ping("Shop");
        pair.EmailRecipients = ["ops@example.com"];
        _store.Pairs = [pair];
        await _sut.LoadAsync(CancellationToken.None);

        // Act
        var errors = await _sut.ChangeEmailsAsync("Shop", new EmailChange(Remove: ["OPS@example.com"]), "admin");

        // Assert
        Assert.Empty(errors);
        Assert.Empty(_sut.Find("Shop")!.EmailRecipients);
        Assert.EndsWith("on, to Smtp:ToEmail in To.", Assert.Single(_logger.Entries).Message);
    }

    // [R]IGHT: The choice between To and Bcc is saved like the other emails, and the addresses stay as they are
    [Fact]
    public async Task ChangeEmailsAsync_SavesRecipientField_AndKeepsTheAddresses()
    {
        // Arrange
        var pair = TestPairs.Ping("Shop");
        pair.EmailRecipients = ["ops@example.com", "dev@example.com"];
        _store.Pairs = [pair];
        await _sut.LoadAsync(CancellationToken.None);

        // Act
        var errors = await _sut.ChangeEmailsAsync("Shop", new EmailChange(RecipientField: EmailRecipientField.Bcc), "admin");

        // Assert
        Assert.Empty(errors);
        var after = _sut.Find("Shop")!;
        Assert.Equal(EmailRecipientField.Bcc, after.EmailRecipientField);
        Assert.Equal(["ops@example.com", "dev@example.com"], after.EmailRecipients);
        Assert.True(after.SendEmails);
        Assert.Equal(EmailRecipientField.Bcc, _store.Pairs![0].EmailRecipientField);
        Assert.EndsWith("on, to 2 addresses in Bcc.", Assert.Single(_logger.Entries).Message);
    }

    // [E]RROR: A wrong address is rejected, and nothing changes
    [Fact]
    public async Task ChangeEmailsAsync_RejectsWrongAddress()
    {
        // Arrange
        _store.Pairs = [TestPairs.Ping("Shop")];
        await _sut.LoadAsync(CancellationToken.None);

        // Act
        var errors = await _sut.ChangeEmailsAsync("Shop", new EmailChange(Add: ["ops@example.com", "ops"]), "admin");

        // Assert
        Assert.Equal(["Pair 'Shop': EmailRecipients: 'ops' is not a valid email address."], errors);
        Assert.Empty(_sut.Find("Shop")!.EmailRecipients);
        Assert.Equal(0, _store.Saves);
    }

    // [E]RROR: A pair that does not exist, for example because it has just been removed in another window
    [Fact]
    public async Task ChangeEmailsAsync_ReturnsError_ForUnknownPair()
    {
        // Arrange
        await _sut.LoadAsync(CancellationToken.None);

        // Act
        var errors = await _sut.ChangeEmailsAsync("Shop", new EmailChange(SendEmails: false), "admin");

        // Assert
        Assert.Equal(["There is no pair 'Shop'."], errors);
        Assert.Equal(0, _store.Saves);
    }

    // [E]RROR: If the change cannot be saved, the old emails stay. Otherwise, the change would be lost after a restart.
    [Fact]
    public async Task ChangeEmailsAsync_ReturnsError_WhenChangeCannotBeSaved()
    {
        // Arrange
        _store.Pairs = [TestPairs.Ping("Shop")];
        await _sut.LoadAsync(CancellationToken.None);
        _store.SaveError = new IOException("Access denied.");

        // Act
        var errors = await _sut.ChangeEmailsAsync("Shop", new EmailChange(SendEmails: false), "admin");

        // Assert
        Assert.Equal(["The pairs cannot be saved (Access denied.). Nothing has changed."], errors);
        Assert.True(_sut.Find("Shop")!.SendEmails);
    }

    // [C]ROSS-CHECK: Two changes at almost the same time, for example from two windows, are both kept. The second one waits until
    // the first one is saved, and is then applied to its result.
    [Fact]
    public async Task ChangeEmailsAsync_KeepsBothChanges_AtTheSameTime()
    {
        // Arrange
        _store.Pairs = [TestPairs.Ping("Shop")];
        await _sut.LoadAsync(CancellationToken.None);
        var saved = new TaskCompletionSource();
        _store.SaveCompleted = saved.Task;

        // Act
        var adding = _sut.ChangeEmailsAsync("Shop", new EmailChange(Add: ["ops@example.com"]), "admin");
        var turningOff = _sut.ChangeEmailsAsync("Shop", new EmailChange(SendEmails: false), "admin");
        saved.SetResult();
        Assert.Empty(await adding);
        Assert.Empty(await turningOff);

        // Assert
        var pair = _sut.Find("Shop")!;
        Assert.False(pair.SendEmails);
        Assert.Equal(["ops@example.com"], pair.EmailRecipients);
    }
}
