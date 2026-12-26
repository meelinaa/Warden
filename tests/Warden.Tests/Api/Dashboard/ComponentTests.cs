using Bunit;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Warden.Api.Dashboard;
using Warden.Domain.StateMachine;
using Warden.Tests.TestDoubles;
using DomainHealth = Warden.Domain.Monitoring.HealthStatus;

namespace Warden.Tests.Api.Dashboard;

/// <summary>
/// Tests the smaller parts of the dashboard.
/// </summary>
public class ComponentTests : DashboardTests
{
    // [R]IGHT: The header shows whether Warden itself works, like /health. Details are in the tooltip.
    [Theory]
    [InlineData(HealthStatus.Healthy, "ok", "Warden works", null)]
    [InlineData(HealthStatus.Degraded, "warn", "Warden works, with a warning", "No emails can be sent: timeout")]
    [InlineData(HealthStatus.Unhealthy, "bad", "Warden has a problem", "No emails can be sent: timeout")]
    public void WardenHealth_ShowsResultOfHealthChecks(HealthStatus status, string cssClass, string text, string? title)
    {
        // Arrange
        var entries = new Dictionary<string, HealthReportEntry>
        {
            ["email"] = new(status, status == HealthStatus.Healthy ? null : "No emails can be sent: timeout", TimeSpan.Zero, null, null)
        };
        _healthChecks.Report = new HealthReport(entries, TimeSpan.Zero);

        // Act
        var health = Render<WardenHealth>().Find(".warden-health");

        // Assert
        Assert.Equal((true, text, title), (health.ClassList.Contains(cssClass), health.TextContent, health.GetAttribute("title")));
    }

    // [E]RROR: The page is closed while its first or a later health check is still running. The check is cancelled, and there is
    // no error, which would end the connection of the dashboard.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task WardenHealth_CancelsCheck_WhenPageIsClosed(int check)
    {
        // Arrange
        var work = new TaskCompletionSource();
        if (check == 1)
            _healthChecks.Work = work.Task;
        Render<WardenHealth>();
        if (check == 2)
        {
            _healthChecks.Work = work.Task;
            _feed.Notify();
            await Wait.UntilAsync(() => _healthChecks.Calls == 2);
        }

        var wasCancelledBefore = _healthChecks.Token.IsCancellationRequested;

        // Act: On the dispatcher of the page. Otherwise, bUnit does not close a page that is just updating itself.
        await Renderer.Dispatcher.InvokeAsync(DisposeComponentsAsync);
        var isCancelled = _healthChecks.Token.IsCancellationRequested;
        work.SetResult(); // The component notices this on its dispatcher.
        await Renderer.Dispatcher.InvokeAsync(() => { });

        // Assert
        Assert.Equal((false, true), (wasCancelledBefore, isCancelled));
        Assert.False(Renderer.UnhandledException.IsCompleted);
    }

    // [R]IGHT: Each result of a check has its own color
    [Theory]
    [InlineData(DomainHealth.Running, "health-ok")]
    [InlineData(DomainHealth.Crashed, "health-bad")]
    [InlineData(DomainHealth.Stopped, "health-off")]
    [InlineData(DomainHealth.Paused, "health-off")]
    [InlineData(DomainHealth.StartPending, "health-pending")]
    [InlineData(null, "health-none")]
    public void HealthBadge_ShowsResultWithColor(DomainHealth? status, string cssClass)
    {
        // Act
        var badge = Render<HealthBadge>(parameters => parameters.Add(badge => badge.Status, status)).Find("span");

        // Assert
        Assert.Contains(cssClass, badge.ClassList);
        Assert.Equal(status?.ToString() ?? "not checked yet", badge.TextContent);
    }

    // [E]RROR: A check that is overdue is highlighted, like in /health
    [Fact]
    public void PairCard_HighlightsOverdueCheck()
    {
        // Arrange
        var pair = TestPairs.Ping("Shop", intervalSeconds: 60);
        var lastCheck = _time.GetUtcNow();
        var snapshot = new PairSnapshot(PairState.Healthy, lastCheck, DomainHealth.Running, null, lastCheck);

        // Act
        var onTime = Render<PairCard>(parameters => parameters.Add(card => card.Pair, new PairView(pair, snapshot, false)).Add(card => card.Now, lastCheck + TimeSpan.FromMinutes(7)));
        var late = Render<PairCard>(parameters => parameters.Add(card => card.Pair, new PairView(pair, snapshot, false)).Add(card => card.Now, lastCheck + TimeSpan.FromMinutes(7) + TimeSpan.FromSeconds(1)));

        // Assert
        Assert.DoesNotContain("late", onTime.Find(".checked").ClassList);
        Assert.Contains("late", late.Find(".checked").ClassList);
    }

    // [R]IGHT: A pair that is being removed says so
    [Fact]
    public void PairCard_ShowsThatPairIsBeingRemoved()
    {
        // Act
        var card = Render<PairCard>(parameters => parameters.Add(card => card.Pair, new PairView(TestPairs.Ping("Shop"), null, true)).Add(card => card.Now, _time.GetUtcNow()));

        // Assert
        Assert.Equal("Being removed. Warden completes a running switch first.", card.Find(".note").TextContent);
    }

    // [R]IGHT: After the sign-in, the user comes back to the page that needed it
    [Fact]
    public void RedirectToLogin_RemembersPage()
    {
        // Arrange
        Navigation.NavigateTo("pair?name=Shop");

        // Act
        Render<RedirectToLogin>();

        // Assert
        Assert.Equal("http://localhost/login?ReturnUrl=%2Fpair%3Fname%3DShop", Navigation.Uri);
    }

    // [R]IGHT: Every state has a description, which the dashboard shows
    [Fact]
    public void StateInfo_DescribesEveryState()
    {
        // Act & Assert
        Assert.Equal(Enum.GetValues<PairState>().Order(), StateInfo.All.Select(info => info.State).Order());
        Assert.All(StateInfo.All, info => Assert.Same(info, StateInfo.Get(info.State)));
    }
}
