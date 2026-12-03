using Microsoft.Extensions.Logging;
using Warden.Application.Storage;
using Warden.Domain.StateMachine;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Application.Storage;

public class PairHistoryTests
{
    private readonly FakeHistoryStore _store = new();
    private readonly CapturingLogger<PairHistory> _logger = new();
    private readonly PairHistory _sut;

    public PairHistoryTests()
    {
        _sut = new PairHistory(_store, _logger);
    }

    private static HistoryEntry CreateEntry(int number, string pair = "Shop")
        => new(pair, DateTimeOffset.UnixEpoch.AddSeconds(number), PairState.Healthy, PairState.Degraded, $"Reason {number}");

    private static IEnumerable<HistoryEntry> CreateEntries(int from, int to) => Enumerable.Range(from, to - from + 1).Select(number => CreateEntry(number));

    private void Add(params IEnumerable<HistoryEntry> entries)
    {
        foreach (var entry in entries)
            _sut.Add(entry);
    }

    // [R]IGHT: The newest change comes first, and every pair has its own history
    [Fact]
    public void GetNewest_ReturnsNewestEntriesOfThePair()
    {
        // Arrange
        Add(CreateEntry(1), CreateEntry(2, "Payment"), CreateEntry(3), CreateEntry(4));

        // Act & Assert
        Assert.Equal([CreateEntry(4), CreateEntry(3)], _sut.GetNewest("Shop", 2));
        Assert.Equal([CreateEntry(4), CreateEntry(3), CreateEntry(1)], _sut.GetNewest("Shop"));
        Assert.Equal([CreateEntry(2, "Payment")], _sut.GetNewest("Payment"));
        Assert.Empty(_sut.GetNewest("Unknown"));
    }

    // [B]OUNDARY: The last 1000 changes of each pair are kept. A pair that keeps changing does not affect the others.
    [Fact]
    public void Add_KeepsTheLast1000EntriesOfEachPair()
    {
        // Act
        Add(CreateEntry(0, "Payment"));
        Add(CreateEntries(1, 1000));
        var oldestBefore = _sut.GetNewest("Shop").Last();
        Add(CreateEntry(1001));

        // Assert
        Assert.Equal(CreateEntry(1), oldestBefore);
        Assert.Equal(CreateEntries(2, 1001).Reverse(), _sut.GetNewest("Shop"));
        Assert.Single(_sut.GetNewest("Payment"));
    }

    // [R]IGHT: The history is also available after a restart, but old entries are not saved again
    [Fact]
    public async Task LoadAsync_RestoresEntries_WithoutSavingThemAgain()
    {
        // Arrange
        _store.Entries.AddRange([CreateEntry(1), CreateEntry(2)]);

        // Act
        await _sut.LoadAsync(CancellationToken.None);
        await _sut.SaveAsync();
        Add(CreateEntry(3));
        await _sut.SaveAsync();

        // Assert
        Assert.Equal([CreateEntry(3), CreateEntry(2), CreateEntry(1)], _sut.GetNewest("Shop"));
        Assert.Equal(CreateEntries(1, 3), _store.Entries);
        Assert.Equal((1, 0), (_store.Appends, _store.Replacements));
    }

    // [B]OUNDARY: Without new entries, nothing is written. New entries are only written once.
    [Fact]
    public async Task SaveAsync_OnlyAppendsNewEntries()
    {
        // Act
        await _sut.SaveAsync();
        Add(CreateEntry(1), CreateEntry(2));
        await _sut.SaveAsync();
        await _sut.SaveAsync();
        Add(CreateEntry(3));
        await _sut.SaveAsync();

        // Assert
        Assert.Equal(CreateEntries(1, 3), _store.Entries);
        Assert.Equal((2, 0), (_store.Appends, _store.Replacements));
    }

    // [E]RROR: If saving fails, the entries are saved later, in the right order and only once
    [Fact]
    public async Task SaveAsync_RepeatsFailedEntries()
    {
        // Arrange
        Add(CreateEntry(1));
        _store.Error = new IOException("disk full");
        await Assert.ThrowsAsync<IOException>(_sut.SaveAsync);
        Add(CreateEntry(2));

        // Act
        _store.Error = null;
        await _sut.SaveAsync();
        await _sut.SaveAsync();

        // Assert
        Assert.Equal(CreateEntries(1, 2), _store.Entries);
    }

    // [C]ROSS-CHECK: A pair can change while the history is being saved. This change is saved the next time.
    [Fact]
    public async Task SaveAsync_KeepsEntries_ThatAreAddedInTheMeantime()
    {
        // Arrange
        Add(CreateEntry(1));
        _store.OnSave = () => Add(CreateEntry(2));

        // Act
        await _sut.SaveAsync();
        _store.OnSave = null;
        var afterFirstSave = _store.Entries.ToList();
        await _sut.SaveAsync();

        // Assert
        Assert.Equal(CreateEntries(1, 1), afterFirstSave);
        Assert.Equal(CreateEntries(1, 2), _store.Entries);
    }

    // [B]OUNDARY: The store must not grow forever. Once most of its entries are no longer needed, they are removed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveAsync_RemovesOldEntries_OnceMostOfThemAreNotNeeded(bool isRestarted)
    {
        // Arrange: 1000 entries are needed, so up to 3000 may be in the store
        Add(CreateEntries(1, 1500));
        await _sut.SaveAsync();
        Add(CreateEntries(1501, 2000));
        await _sut.SaveAsync();
        Add(CreateEntries(2001, 3000));
        await _sut.SaveAsync();
        var countBefore = _store.Entries.Count;

        var sut = _sut;
        if (isRestarted)
        {
            sut = new PairHistory(_store, _logger);
            await sut.LoadAsync(CancellationToken.None);
        }

        // Act: The first 500 entries were never saved, because they were not needed any more at that time.
        // The last entry is only added to the others again.
        for (var number = 3001; number <= 3502; number++)
        {
            sut.Add(CreateEntry(number));
            await sut.SaveAsync();
        }

        // Assert
        Assert.Equal(2500, countBefore);
        Assert.Equal(1, _store.Replacements);
        Assert.Equal(CreateEntries(2502, 3502), _store.Entries);
    }

    // [E]RROR: Another program can prevent that old entries are removed, for example because it reads the file. Nothing gets lost,
    // so this is only a warning. New entries are still saved, and with each of them, Warden tries again to remove the old ones.
    [Fact]
    public async Task SaveAsync_SavesNewEntries_WhenOldOnesCannotBeRemoved()
    {
        // Arrange: 3000 entries are in the store, but only 1000 of them are still needed
        for (var number = 1; number <= 3000; number += 1000)
        {
            Add(CreateEntries(number, number + 999));
            await _sut.SaveAsync();
        }

        _store.ReplaceError = new IOException("file in use");

        // Act & Assert
        Add(CreateEntry(3001));
        await _sut.SaveAsync();
        await _sut.SaveAsync(); // Without new entries, there is nothing to do.
        Assert.Equal(CreateEntries(1, 3001), _store.Entries);
        Assert.Equal((4, 1), (_store.Appends, _store.Replacements));
        Assert.Equal((LogLevel.Warning, "Old entries cannot be removed from the history (file in use). New ones are still saved. Warden tries again after the next change."),
            Assert.Single(_logger.Entries.Select(entry => (entry.Level, entry.Message))));

        _store.ReplaceError = null;
        Add(CreateEntry(3002));
        await _sut.SaveAsync();
        Assert.Equal(CreateEntries(2003, 3002), _store.Entries);
        Assert.Equal((5, 2), (_store.Appends, _store.Replacements));
        Assert.Single(_logger.Entries);
    }

    // [B]OUNDARY: The case of the name does not matter, like in the settings. If it is changed there, the history is kept.
    [Fact]
    public void GetNewest_IgnoresCaseOfTheName()
    {
        // Act
        Add(CreateEntry(1, "shop"), CreateEntry(2, "Shop"));

        // Assert
        Assert.Equal([CreateEntry(2, "Shop"), CreateEntry(1, "shop")], _sut.GetNewest("SHOP"));
    }

    // [C]ROSS-CHECK: After old entries have been removed, the entries of all pairs are still in the right order
    [Fact]
    public async Task SaveAsync_KeepsTheOrderOfAllPairs_WhenOldEntriesAreRemoved()
    {
        // Arrange: 1002 entries are needed, so up to 3004 may be in the store
        Add(CreateEntry(0, "Payment"));
        for (var number = 1; number <= 3003; number++)
        {
            Add(number == 3001 ? CreateEntry(number, "Payment") : CreateEntry(number));
            await _sut.SaveAsync();
        }

        var replacementsBefore = _store.Replacements;

        // Act
        Add(CreateEntry(3004));
        await _sut.SaveAsync();

        // Assert
        Assert.Equal((0, 1), (replacementsBefore, _store.Replacements));
        Assert.Equal([CreateEntry(0, "Payment"), .. CreateEntries(2004, 3000), CreateEntry(3001, "Payment"), .. CreateEntries(3002, 3004)], _store.Entries);
    }

    // [P]ERFORMANCE: All pairs, the API and the background use the history at the same time, and no entry gets lost
    [Fact]
    public async Task History_CanBeUsedByManyThreads()
    {
        // Act
        var pairs = Enumerable.Range(0, 8).Select(pair => Task.Run(() =>
        {
            for (var number = 1; number <= 500; number++)
            {
                _sut.Add(CreateEntry(number, $"Pair {pair}"));
                _sut.GetNewest($"Pair {(pair + 1) % 8}", 10);
            }
        })).ToArray();
        while (!pairs.All(pair => pair.IsCompleted))
            await _sut.SaveAsync();
        await Task.WhenAll(pairs);
        await _sut.SaveAsync();

        // Assert
        for (var pair = 0; pair < 8; pair++)
        {
            var name = $"Pair {pair}";
            Assert.Equal(Enumerable.Range(1, 500).Select(number => CreateEntry(number, name)), _store.Entries.Where(entry => entry.Pair == name));
        }
    }
}
