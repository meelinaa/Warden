using Bunit;
using Warden.Api.Dashboard;
using Warden.Api.Dashboard.Pages;
using Warden.Domain.Monitoring;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Api.Dashboard;

public class OverviewTests : DashboardTests
{
    private string Count(string state)
        => _rendered!.FindAll(".state-summary li").Single(item => item.QuerySelector(".state")!.TextContent == state).QuerySelector("b")!.TextContent;

    private IRenderedComponent<Overview>? _rendered;

    // [R]IGHT: Every state is shown with the number of its pairs, also states without pairs
    [Fact]
    public async Task ShowsNumberOfPairs_ForEveryState()
    {
        // Arrange
        await UsePairsAsync(TestPairs.Ping("Shop"), TestPairs.Ping("Payment"), TestPairs.Ping("Search"));
        await CheckAsync("Shop");
        await CheckAsync("Payment");

        // Act
        _rendered = Render<Overview>();

        // Assert
        Assert.Equal(["Startup", "Healthy", "Degraded", "FallbackActive", "MainDown", "Recovering", "Maintenance", "Not monitored"],
            _rendered.FindAll(".state-summary .state").Select(state => state.TextContent));
        Assert.Equal(("2", "0", "1"), (Count("Healthy"), Count("Degraded"), Count("Not monitored")));
        Assert.Contains("empty", _rendered.FindAll(".state-summary li")[0].ClassList);
    }

    // [R]IGHT: Every pair has a card with its state and its services, in the order in which the pairs were added
    [Fact]
    public async Task ShowsCardOfEveryPair()
    {
        // Arrange
        await UsePairsAsync(TestPairs.Ping("Shop"), TestPairs.Ping("Payment"));
        await CheckAsync("Shop", HealthStatus.Crashed);

        // Act
        _rendered = Render<Overview>();

        // Assert
        var cards = _rendered.FindAll(".card");
        Assert.Equal(["Shop", "Payment"], cards.Select(card => card.QuerySelector("h2")!.TextContent));
        Assert.Equal("pair?name=Shop", cards[0].QuerySelector("h2 a")!.GetAttribute("href"));
        Assert.Equal(("Degraded", "Crashed"), (cards[0].QuerySelector(".state")!.TextContent, cards[0].QuerySelector(".health")!.TextContent));
        Assert.Equal("Not monitored", cards[1].QuerySelector(".state")!.TextContent);
        Assert.Contains("Warden does not monitor this pair.", cards[1].TextContent);
    }

    // [R]IGHT: A card says when the emails of its pair are turned off, so this is not forgotten
    [Fact]
    public async Task Card_ShowsTurnedOffEmails()
    {
        // Arrange
        var quiet = TestPairs.Ping("Shop");
        quiet.SendEmails = false;
        await UsePairsAsync(quiet, TestPairs.Ping("Payment"));

        // Act
        _rendered = Render<Overview>();

        // Assert
        Assert.Equal([1, 0], _rendered.FindAll(".card").Select(card => card.QuerySelectorAll(".mail-off").Length));
        Assert.Equal("Emails off", _rendered.Find(".mail-off").TextContent);
    }

    // [B]OUNDARY: Without pairs, the page explains what to do. Only a signed-in user can add pairs.
    [Fact]
    public async Task ShowsHowToAddPairs_WithoutPairs()
    {
        // Arrange
        await UsePairsAsync();

        // Act
        _rendered = Render<Overview>();

        // Assert
        Assert.Equal("No pairs yet", _rendered.Find(".empty h2").TextContent);
        Assert.Equal("To add pairs, Sign in first.", _rendered.Find(".hint").TextContent);
        Assert.Empty(_rendered.FindAll("a.button"));
    }

    // [B]OUNDARY: Without a login in the settings, nobody can sign in, so the page says how to set one up
    [Fact]
    public async Task ShowsHowToSetUpLogin_WithoutLogin()
    {
        // Arrange
        _settings.Value = new DashboardSettings();
        await UsePairsAsync();

        // Act
        _rendered = Render<Overview>();

        // Assert
        Assert.Contains(@".\scripts\warden.ps1 password", _rendered.Find(".hint").TextContent);
    }

    // [R]IGHT: A signed-in user can add pairs
    [Fact]
    public async Task ShowsButtonsToAddPairs_WhenSignedIn()
    {
        // Arrange
        await UsePairsAsync();
        SignIn();

        // Act
        _rendered = Render<Overview>();

        // Assert
        Assert.Equal(["Add pair", "Add the first pair"], _rendered.FindAll("a.button").Select(link => link.TextContent));
    }

    // [R]IGHT: A change of a state is shown at once, without reloading the page
    [Fact]
    public async Task UpdatesItself_WhenSomethingChanges()
    {
        // Arrange
        await UsePairsAsync(TestPairs.Ping("Shop"));
        _rendered = Render<Overview>();
        var before = _rendered.Find(".card .state").TextContent;

        // Act
        await CheckAsync("Shop");
        _feed.Notify();

        // Assert
        Assert.Equal("Not monitored", before);
        _rendered.WaitForAssertion(() => Assert.Equal("Healthy", _rendered.Find(".card .state").TextContent));
    }

    // [R]IGHT: Times like "3 s ago" stay current, also without changes
    [Fact]
    public async Task UpdatesTimes_EverySecond()
    {
        // Arrange
        await UsePairsAsync(TestPairs.Ping("Shop"));
        await CheckAsync("Shop");
        _rendered = Render<Overview>();
        var before = _rendered.Find(".card .checked").TextContent;

        // Act
        _time.Advance(TimeSpan.FromSeconds(1));

        // Assert
        Assert.Equal("Last check: 0 s ago", before);
        _rendered.WaitForAssertion(() => Assert.Equal("Last check: 1 s ago", _rendered.Find(".card .checked").TextContent));
    }
}
