using Bunit;
using Warden.Api.Dashboard.Pages;
using Warden.Application.Storage;
using Warden.Domain.StateMachine;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Api.Dashboard;

public class PairPageTests : DashboardTests
{
    private IRenderedComponent<PairPage> Open(string name)
    {
        Navigation.NavigateTo($"pair?name={Uri.EscapeDataString(name)}");
        return Render<PairPage>();
    }

    private static Task ClickAsync(IRenderedComponent<PairPage> page, string text)
        => ClickAsync(page, () => page.FindAll("button").Single(button => button.TextContent == text));

    // [B]OUNDARY: An old link or a typing mistake
    [Fact]
    public async Task ShowsThatPairDoesNotExist()
    {
        // Arrange
        await UsePairsAsync(TestPairs.Ping("Shop"));

        // Act
        var page = Open("Unknown");

        // Assert
        Assert.Equal(("Pair not found", "There is no pair \"Unknown\"."), (page.Find("h1").TextContent, page.Find(".lead").TextContent));
    }

    // [R]IGHT: The page shows the state among all states, the services, the settings and the history. The case of the name does not matter.
    [Fact]
    public async Task ShowsStateServicesSettingsAndHistory()
    {
        // Arrange
        await UsePairsAsync(TestPairs.Ping("Shop"));
        await CheckAsync("Shop");
        _history.Add(new HistoryEntry("Shop", _time.GetUtcNow(), PairState.Startup, PairState.Healthy, "The main service is running."));

        // Act
        var page = Open("SHOP");

        // Assert
        Assert.Equal("Shop", page.Find("h1").TextContent);
        Assert.Equal(7, page.FindAll(".state-path li").Count);
        Assert.Equal("Healthy", page.Find(".state-path li.current").TextContent.Trim());
        Assert.Equal("The main service does the work. The fallback is stopped.", page.Find(".state-meaning").TextContent);
        Assert.Equal(["Main", "URL", "Running", "Fallback", "none", ""], page.FindAll(".facts th, .facts td").Select(cell => cell.TextContent.Trim()));
        Assert.Contains("automatically, first after 60 s", page.Find(".settings").TextContent);
        var row = page.Find(".history tbody tr");
        Assert.Equal(["Startup", "Healthy"], row.QuerySelectorAll(".state").Select(state => state.TextContent));
        Assert.Contains("The main service is running.", row.TextContent);
    }

    // [B]OUNDARY: A pair that is not monitored has no state and no history yet
    [Fact]
    public async Task ShowsPairThatIsNotMonitored()
    {
        // Arrange
        await UsePairsAsync(TestPairs.Ping("Shop"));

        // Act
        var page = Open("Shop");

        // Assert
        Assert.Contains("Not monitored", page.Find(".lead").TextContent);
        Assert.Empty(page.FindAll(".state-path li.current"));
        Assert.Equal("No changes of the state yet.", page.Find("section.history-section .hint").TextContent);
    }

    // [R]IGHT: A pair is only removed after a confirmation, which says what happens to its services
    [Fact]
    public async Task RemovesPair_AfterConfirmation()
    {
        // Arrange
        await UsePairsAsync(TestPairs.Ping("Shop"));
        await CheckAsync("Shop");
        SignIn();
        var page = Open("shop");

        // Act
        await ClickAsync(page, "Remove pair…");
        var confirmation = page.Find(".danger p").TextContent;
        await ClickAsync(page, "Remove Shop");

        // Assert
        Assert.Contains("so only the fallback keeps running.", confirmation);
        Assert.Contains("Afterwards, Warden neither starts nor stops the services any more.", confirmation);
        page.WaitForAssertion(() => Assert.Equal("Shop has been removed", page.Find("h1").TextContent));
        Assert.Equal(["Shop"], _monitoring.Stopped);
        Assert.Empty(Catalog.Pairs);
    }

    // [I]NVERSE: The removal can be cancelled
    [Fact]
    public async Task KeepsPair_WhenRemovalIsCancelled()
    {
        // Arrange
        await UsePairsAsync(TestPairs.Ping("Shop"));
        SignIn();
        var page = Open("Shop");

        // Act
        await ClickAsync(page, "Remove pair…");
        await ClickAsync(page, "Cancel");

        // Assert
        Assert.Equal(["Remove pair…"], page.FindAll(".danger button").Select(button => button.TextContent));
        Assert.Empty(_monitoring.Stopped);
    }

    // [E]RROR: The sign-in is checked again before the change, because it may have expired since the page was opened
    [Fact]
    public async Task DoesNotRemovePair_WhenSignInHasExpired()
    {
        // Arrange
        await UsePairsAsync(TestPairs.Ping("Shop"));
        SignInWithExpiredSession();
        var page = Open("Shop");

        // Act
        await ClickAsync(page, "Remove pair…");
        await ClickAsync(page, "Remove Shop");

        // Assert
        page.WaitForAssertion(() => Assert.Equal("Your sign-in has expired. Sign in again to remove the pair.", page.Find(".errors").TextContent.Trim()));
        Assert.Empty(_monitoring.Stopped);
        Assert.Single(Catalog.Pairs);
    }

    // [E]RROR: If the change cannot be saved, the page says why, and nothing changes
    [Fact]
    public async Task ShowsError_WhenRemovalCannotBeSaved()
    {
        // Arrange
        await UsePairsAsync(TestPairs.Ping("Shop"));
        SignIn();
        var page = Open("Shop");
        _store.SaveError = new IOException("Access denied.");

        // Act
        await ClickAsync(page, "Remove pair…");
        await ClickAsync(page, "Remove Shop");

        // Assert
        page.WaitForAssertion(() => Assert.Equal("The pairs cannot be saved (Access denied.). Nothing has changed.", page.Find(".errors").TextContent.Trim()));
        Assert.Equal("Shop", page.Find("h1").TextContent);
    }

    // [R]IGHT: While the running switch is completed, the page says so
    [Fact]
    public async Task ShowsThatPairIsBeingRemoved()
    {
        // Arrange
        await UsePairsAsync(TestPairs.Ping("Shop"));
        SignIn();
        var stopped = new TaskCompletionSource();
        _monitoring.StopCompleted = stopped.Task;
        var page = Open("Shop");

        // Act
        await ClickAsync(page, "Remove pair…");
        await ClickAsync(page, "Remove Shop");

        // Assert
        page.WaitForAssertion(() => Assert.StartsWith("Removing…", page.Find(".danger p").TextContent));
        stopped.SetResult();
        page.WaitForAssertion(() => Assert.Equal("Shop has been removed", page.Find("h1").TextContent));
    }

    // [B]OUNDARY: Without a sign-in, the page says how to get one
    [Fact]
    public async Task ShowsHowToSignIn_WhenNotSignedIn()
    {
        // Arrange
        await UsePairsAsync(TestPairs.Ping("Shop"));

        // Act
        var page = Open("Shop");

        // Assert
        Assert.Empty(page.FindAll(".danger button"));
        Assert.Equal("To remove this pair, Sign in first.", page.Find(".danger .hint").TextContent);
    }
}
