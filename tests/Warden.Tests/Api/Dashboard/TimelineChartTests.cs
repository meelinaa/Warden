using AngleSharp.Dom;
using Bunit;
using Warden.Api.Dashboard;
using Warden.Application.Storage;
using Warden.Domain.StateMachine;

namespace Warden.Tests.Api.Dashboard;

/// <summary>
/// Tests the timeline on the page of a pair. The time zone of the test clock is UTC, and now is Thursday, 3 December 2026, 12:00.
/// </summary>
public class TimelineChartTests : DashboardTests
{
    /// <summary>
    /// From 10:30 to 10:45, the main service failed. Before 10:00, Warden had no result.
    /// </summary>
    private static readonly HistoryEntry[] Outage =
    [
        Change(45, PairState.Recovering, PairState.Healthy),
        Change(40, PairState.FallbackActive, PairState.Recovering),
        Change(30, PairState.Healthy, PairState.FallbackActive),
        Change(0, PairState.Startup, PairState.Healthy)
    ];

    private static HistoryEntry Change(int minutesAfterTen, PairState from, PairState to)
        => new("Shop", new DateTimeOffset(2026, 12, 3, 10, minutesAfterTen, 0, TimeSpan.Zero), from, to, "Test");

    private IRenderedComponent<TimelineChart> RenderChart(IReadOnlyList<HistoryEntry>? changes = null, bool isMonitored = true)
        => Render<TimelineChart>(parameters => parameters
            .Add(chart => chart.Changes, changes ?? Outage)
            .Add(chart => chart.IsMonitored, isMonitored)
            .Add(chart => chart.Now, _time.GetUtcNow()));

    private static IElement[] Bars(IRenderedComponent<TimelineChart> chart) => [.. chart.FindAll(".bars .bar")];

    private static void Click(IRenderedComponent<TimelineChart> chart, string text)
        => chart.FindAll("button").Single(button => button.TextContent == text || button.GetAttribute("aria-label") == text).Click();

    // [R]IGHT: At first, the timeline shows the last 24 hours. Every bar has the color of its worst problem and says what happened.
    [Fact]
    public void ShowsLastDay_InHours()
    {
        // Act
        var chart = RenderChart();

        // Assert
        var bars = Bars(chart);
        Assert.Equal(24, bars.Length);
        Assert.Equal("Wed 2 Dec, 13:00 – now", chart.Find(".timeline-range").TextContent);
        Assert.Contains("bar-fallback", bars[21].ClassName);
        Assert.Equal("Thu 3 Dec, 10:00–11:00: Healthy 45 min, FallbackActive 10 min, Recovering 5 min, 1 outage began", bars[21].GetAttribute("aria-label"));
        Assert.Contains("bar-healthy", bars[22].ClassName);
        Assert.Contains("bar-future", bars[23].ClassName);
        Assert.All(bars[..21], bar => Assert.Contains("bar-none", bar.ClassName));
        Assert.Equal("Click to see the minutes", bars[21].QuerySelector(".tip-hint")!.TextContent);
        Assert.Equal(("Hours", "true"), (chart.Find(".segmented button.active").TextContent, chart.Find(".segmented button.active").GetAttribute("aria-pressed")));
    }

    // [R]IGHT: The summary says how healthy the pair was in this time, how often it failed and how long there was no result
    [Fact]
    public void SummarizesShownTime()
    {
        // Act
        var summary = RenderChart().FindAll(".timeline-summary span").Select(part => part.TextContent);

        // Assert
        Assert.Equal(["87.5 % healthy", "1 outage", "15 min with problems", "21 h 0 min without result"], summary);
    }

    // [B]OUNDARY: Without any result, there is no share. A single short problem never shows 100 %.
    [Theory]
    [InlineData(false, "No result of a check in this time")]
    [InlineData(true, "99.9 % healthy")]
    public void Summary_RoundsDown(bool hasShortProblem, string expected)
    {
        // Arrange
        HistoryEntry[] changes = hasShortProblem
            ?
            [
                new("Shop", _time.GetUtcNow().AddHours(-20).AddSeconds(1), PairState.Degraded, PairState.Healthy, "Test"),
                new("Shop", _time.GetUtcNow().AddHours(-20), PairState.Healthy, PairState.Degraded, "Test"),
                new("Shop", _time.GetUtcNow().AddDays(-2), PairState.Startup, PairState.Healthy, "Test")
            ]
            : [];

        // Act
        var summary = RenderChart(changes).Find(".timeline-summary span").TextContent;

        // Assert
        Assert.Equal(expected, summary);
    }

    // [R]IGHT: The scale can be changed. Minutes cannot be divided further, so their bars are no buttons.
    [Theory]
    [InlineData("Minutes", 60, 0)]
    [InlineData("Days", 30, 30)]
    [InlineData("Months", 12, 12)]
    public void ChangesScale(string scale, int expectedBars, int expectedButtons)
    {
        // Arrange
        var chart = RenderChart();

        // Act
        Click(chart, scale);

        // Assert
        Assert.Equal(expectedBars, Bars(chart).Length);
        Assert.Equal(expectedButtons, chart.FindAll(".bars button.bar").Count);
        Assert.Equal(scale, chart.Find(".segmented button.active").TextContent);
    }

    // [R]IGHT: A click on a bar shows its time in smaller bars, for example the minutes of an hour. "Now" returns to the current time.
    [Fact]
    public void ZoomsIntoBar_AndReturnsToNow()
    {
        // Arrange
        var chart = RenderChart();

        // Act
        Bars(chart)[21].Click();
        var zoomed = (Bars(chart).Length, chart.Find(".timeline-range").TextContent, chart.Find(".segmented button.active").TextContent);
        var outageBars = Bars(chart).Count(bar => bar.ClassName!.Contains("bar-fallback", StringComparison.Ordinal));
        Click(chart, "Now");

        // Assert
        Assert.Equal((60, "Thu 3 Dec, 10:00 – Thu 3 Dec, 11:00", "Minutes"), zoomed);
        Assert.Equal(10, outageBars);
        Assert.Equal("Thu 3 Dec, 11:01 – now", chart.Find(".timeline-range").TextContent);
    }

    // [B]OUNDARY: A day has as many hours as its bar, also when the clock is changed. A month shows its own days.
    [Fact]
    public void ZoomsIntoMonth_ShowsItsDays()
    {
        // Arrange
        var chart = RenderChart();
        Click(chart, "Months");

        // Act
        Bars(chart)[^2].Click(); // November

        // Assert
        Assert.Equal(30, Bars(chart).Length);
        Assert.Equal("1 Nov 2026 – 30 Nov 2026", chart.Find(".timeline-range").TextContent);
    }

    // [R]IGHT: After a zoom, earlier and later show the whole bar before and after it, for example the whole previous month.
    // After the current month, the timeline moves on with the time again.
    [Fact]
    public void MovesByWholeBars_AfterZoom()
    {
        // Arrange
        var chart = RenderChart();
        Click(chart, "Months");
        Bars(chart)[^2].Click(); // November

        // Act
        Click(chart, "Earlier");
        var october = (chart.Find(".timeline-range").TextContent, Bars(chart).Length);
        Click(chart, "Later");
        Click(chart, "Later");
        var december = (chart.Find(".timeline-range").TextContent, Bars(chart).Length);
        Click(chart, "Later");

        // Assert
        Assert.Equal(("1 Oct 2026 – 31 Oct 2026", 31), october);
        Assert.Equal(("1 Dec 2026 – 31 Dec 2026", 31), december);
        Assert.Equal(("4 Nov 2026 – 3 Dec 2026", 30), (chart.Find(".timeline-range").TextContent, Bars(chart).Length));
    }

    // [R]IGHT: Earlier and later move by the shown time. Later is only possible before now.
    [Fact]
    public void MovesToEarlierAndLaterTime()
    {
        // Arrange
        var chart = RenderChart();
        var laterAtFirst = chart.Find("[aria-label=Later]").HasAttribute("disabled");

        // Act
        Click(chart, "Earlier");
        var earlier = chart.Find(".timeline-range").TextContent;
        var laterAfterwards = chart.Find("[aria-label=Later]").HasAttribute("disabled");
        Click(chart, "Later");

        // Assert
        Assert.Equal((true, false), (laterAtFirst, laterAfterwards));
        Assert.Equal("Tue 1 Dec, 13:00 – Wed 2 Dec, 13:00", earlier);
        Assert.Equal("Wed 2 Dec, 13:00 – now", chart.Find(".timeline-range").TextContent);
    }

    // [B]OUNDARY: A pair that is not monitored has no result after its last change
    [Fact]
    public void ShowsNoResult_AfterLastChange_WhenPairIsNotMonitored()
    {
        // Act
        var bars = Bars(RenderChart(isMonitored: false));

        // Assert
        Assert.Contains("bar-none", bars[22].ClassName);
        Assert.Equal("Thu 3 Dec, 11:00–12:00: no result 1 h 0 min", bars[22].GetAttribute("aria-label"));
    }

    // [R]IGHT: The legend only names the states that occur, and the time without result
    [Fact]
    public void Legend_NamesShownStates()
    {
        // Act
        var legend = RenderChart().FindAll(".timeline-legend li").Select(item => item.TextContent);

        // Assert
        Assert.Equal(["Healthy", "FallbackActive", "Recovering", "No result"], legend);
    }
}
