using Bunit;
using Warden.Api.Dashboard.Pages;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Api.Dashboard;

public class AddPairTests : DashboardTests
{
    private IRenderedComponent<AddPair> Open()
    {
        Navigation.NavigateTo("add");
        return Render<AddPair>();
    }

    private static void EnterPingPair(IRenderedComponent<AddPair> page, string name, string url)
    {
        page.Find("#pair-name").Change(name);
        page.Find("#main-service-type").Change("Ping");
        page.Find("#main-service-url").Change(url);
        page.Find("#fallback-type").Change("None");
    }

    // [R]IGHT: A new pair is saved, monitored at once, and its page is opened
    [Fact]
    public async Task AddsPair_AndOpensItsPage()
    {
        // Arrange
        await UsePairsAsync();
        SignIn();
        var page = Open();
        EnterPingPair(page, " Shop ", "http://localhost:5001/health");

        // Act
        page.Find("form").Submit();

        // Assert
        page.WaitForAssertion(() => Assert.EndsWith("/pair?name=Shop", Navigation.Uri));
        var pair = Assert.Single(Catalog.Pairs);
        Assert.Equal(("Shop", "Ping", "http://localhost:5001/health", "None"), (pair.Name, pair.Main.Type, pair.Main.HealthCheckUrl, pair.Fallback.Type));
        Assert.Equal(["Shop"], _monitoring.Started);
    }

    // [R]IGHT: The settings when Warden switches can be changed as well
    [Fact]
    public async Task AddsPair_WithChangedSettings()
    {
        // Arrange
        await UsePairsAsync();
        SignIn();
        var page = Open();
        EnterPingPair(page, "Shop", "http://localhost:5001/health");
        page.Find("#interval").Change("2");
        page.Find("#failures").Change("4");
        page.Find("#successes").Change("5");
        page.Find("#pending").Change("90");
        page.Find("#delay").Change("120");
        page.Find(".check input").Change(false);

        // Act
        page.Find("form").Submit();

        // Assert
        page.WaitForAssertion(() => Assert.Single(Catalog.Pairs));
        var pair = Catalog.Pairs[0];
        Assert.Equal((2, 4, 5, 90, 120, false),
            (pair.HealthCheckIntervalSeconds, pair.FailureThreshold, pair.RecoveryThreshold, pair.PendingTimeoutSeconds, pair.RecoveryDelaySeconds, pair.AutomaticRecovery));
    }

    // [E]RROR: The pair is checked like all pairs when Warden starts, and the page shows every mistake
    [Fact]
    public async Task ShowsMistakes_AndAddsNothing()
    {
        // Arrange
        await UsePairsAsync(TestPairs.Ping("Shop"));
        SignIn();
        var page = Open();
        EnterPingPair(page, "shop", "localhost:5001");

        // Act
        page.Find("form").Submit();

        // Assert
        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll(".errors li").Count));
        Assert.Equal(["Pair 'shop', Main: HealthCheckUrl 'localhost:5001' is not valid. It must start with http:// or https://.",
            "The pair name 'Shop' is used 2 times. Each pair needs its own name. Upper and lower case do not matter."],
            page.FindAll(".errors li").Select(item => item.TextContent));
        Assert.Single(Catalog.Pairs);
        Assert.Empty(_monitoring.Started);
    }

    // [B]OUNDARY: A pair needs a name
    [Fact]
    public async Task AsksForName()
    {
        // Arrange
        await UsePairsAsync();
        SignIn();
        var page = Open();

        // Act
        page.Find("#pair-name").Change("  ");
        page.Find("form").Submit();

        // Assert
        Assert.Equal("Enter a name for the pair.", page.Find(".errors").TextContent.Trim());
    }

    // [E]RROR: The sign-in is checked again before the change, because it may have expired since the page was opened
    [Fact]
    public async Task AddsNothing_WhenSignInHasExpired()
    {
        // Arrange
        await UsePairsAsync();
        SignInWithExpiredSession();
        var page = Open();
        EnterPingPair(page, "Shop", "http://localhost:5001/health");

        // Act
        page.Find("form").Submit();

        // Assert
        page.WaitForAssertion(() => Assert.Equal("Your sign-in has expired. Sign in again to add the pair.", page.Find(".errors").TextContent.Trim()));
        Assert.Empty(Catalog.Pairs);
    }

    // [R]IGHT: The form only asks for what the chosen type needs
    [Fact]
    public async Task AsksOnlyForSettingsOfType()
    {
        // Arrange
        await UsePairsAsync();
        SignIn();
        var page = Open();

        // Act & Assert
        page.Find("#main-service-type").Change("Docker");
        Assert.Equal(["Type", "Name of the container", "Additional URL that must answer (optional)"], page.FindAll("fieldset")[0].QuerySelectorAll("label").Select(label => label.TextContent));

        page.Find("#main-service-type").Change("Ping");
        Assert.Equal(["Type", "URL that must answer"], page.FindAll("fieldset")[0].QuerySelectorAll("label").Select(label => label.TextContent));

        page.Find("#fallback-type").Change("None");
        Assert.Equal(["Type"], page.FindAll("fieldset")[1].QuerySelectorAll("label").Select(label => label.TextContent));
        Assert.Equal("Warden only restarts the main service when it fails.", page.FindAll("fieldset")[1].QuerySelector(".hint")!.TextContent);
    }

    // [B]OUNDARY: Only a fallback may be None, and Windows services are only offered on Windows
    [Fact]
    public async Task OffersOnlyPossibleTypes()
    {
        // Arrange
        await UsePairsAsync();
        SignIn();

        // Act
        var page = Open();

        // Assert
        var windows = OperatingSystem.IsWindows() ? new[] { "WindowsService" } : [];
        Assert.Equal([.. windows, "Docker", "Ping"], page.FindAll("#main-service-type option").Select(option => option.GetAttribute("value")));
        Assert.Equal([.. windows, "Docker", "Ping", "None"], page.FindAll("#fallback-type option").Select(option => option.GetAttribute("value")));
    }
}
