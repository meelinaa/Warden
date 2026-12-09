using Warden.Api.Dashboard;
using Warden.Application.Storage;
using Warden.Domain.StateMachine;

namespace Warden.Tests.Api.Dashboard;

public class TimelineTests
{
    private static readonly DateTimeOffset Ten = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Like Central Europe: one hour ahead of UTC, two in summer. The clock is set forward on the last Sunday of March at 2:00,
    /// and back on the last Sunday of October at 3:00. Built here, so the tests do not depend on the time zones of the computer.
    /// </summary>
    private static readonly TimeZoneInfo Europe = TimeZoneInfo.CreateCustomTimeZone("Test Europe", TimeSpan.FromHours(1), "Test Europe", "Winter", "Summer",
    [
        TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 5, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 3, 0, 0), 10, 5, DayOfWeek.Sunday))
    ]);

    /// <summary>
    /// The clock is changed at midnight: forward on 29 March, back on 25 October. Then a day does not begin at 0:00, or 0:00 occurs twice.
    /// </summary>
    private static readonly TimeZoneInfo Midnight = TimeZoneInfo.CreateCustomTimeZone("Test Midnight", TimeSpan.FromHours(1), "Test Midnight", "Winter", "Summer",
    [
        TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 0, 0, 0), 3, 29),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 1, 0, 0), 10, 25))
    ]);

    /// <summary>
    /// The changes in their order, from minutes after ten o'clock. The history returns them the other way round.
    /// </summary>
    private static HistoryEntry[] History(params (int Minute, PairState From, PairState To)[] changes)
        => [.. changes.Select(change => new HistoryEntry("Shop", Ten.AddMinutes(change.Minute), change.From, change.To, "Test")).Reverse()];

    private static DateTimeOffset[] Hours(int count) => [.. Enumerable.Range(0, count + 1).Select(hour => Ten.AddHours(hour))];

    private static string Describe(TimelineBar bar)
        => string.Join(", ", [.. bar.Durations.OrderBy(duration => duration.Key).Select(duration => $"{duration.Key} {duration.Value.TotalMinutes}"),
            $"no result {bar.NoResult.TotalMinutes}", $"outages {bar.Outages}"]);

    // [R]IGHT: Every bar knows how long the pair was in each state, and its color is the worst problem, even if it was short
    [Fact]
    public void Build_SumsUpEveryState_AndShowsWorstProblem()
    {
        // Arrange
        var history = History(
            (0, PairState.Startup, PairState.Healthy),
            (30, PairState.Healthy, PairState.Degraded),
            (35, PairState.Degraded, PairState.FallbackActive),
            (70, PairState.FallbackActive, PairState.Recovering),
            (80, PairState.Recovering, PairState.Healthy),
            (100, PairState.Healthy, PairState.Degraded),
            (101, PairState.Degraded, PairState.Healthy));

        // Act
        var bars = Timeline.Build(history, isMonitored: true, Ten.AddHours(2), Hours(2));

        // Assert
        Assert.Equal(
            ["Healthy 30, Degraded 5, FallbackActive 25, no result 0, outages 1", "Healthy 39, Degraded 1, FallbackActive 10, Recovering 10, no result 0, outages 0"],
            bars.Select(Describe));
        Assert.Equal([PairState.FallbackActive, PairState.FallbackActive], bars.Select(bar => bar.Shown));
    }

    // [B]OUNDARY: Before the first change, while Warden was stopped, and after the last change of a pair that is not monitored,
    // there is no result. The current bar only counts until now, and a later bar has not begun yet.
    [Theory]
    [InlineData(true, "Healthy 11, no result 49, outages 0", "Healthy 30, no result 0, outages 0")]
    [InlineData(false, "Healthy 10, no result 50, outages 0", "no result 30, outages 0")]
    public void Build_CountsTimeWithoutResult(bool isMonitored, string expectedFirst, string expectedSecond)
    {
        // Arrange: Warden was stopped from 10:20 on. The first result after the restart came at 10:59. Now it is 11:30.
        var history = History(
            (10, PairState.Startup, PairState.Healthy),
            (20, PairState.Healthy, PairState.Startup),
            (59, PairState.Startup, PairState.Healthy));
        var borders = new[] { Ten, Ten.AddHours(1), Ten.AddHours(2), Ten.AddHours(3) };

        // Act
        var bars = Timeline.Build(history, isMonitored, Ten.AddMinutes(90), borders);

        // Assert
        Assert.Equal([expectedFirst, expectedSecond], bars.Take(2).Select(Describe));
        Assert.Equal((false, false, true), (bars[0].IsFuture, bars[1].IsFuture, bars[2].IsFuture));
        Assert.Null(bars[2].Shown);
    }

    // [R]IGHT: Without problems, the bar shows what lasted longest. If there was mostly no result, it shows nothing.
    [Theory]
    [InlineData(40, 20, 0, PairState.Maintenance)]
    [InlineData(20, 40, 0, PairState.Healthy)]
    [InlineData(10, 10, 40, null)]
    [InlineData(30, 0, 30, PairState.Maintenance)]
    public void Shown_IsLongestState_WithoutProblems(int maintenance, int healthy, int noResult, PairState? expected)
    {
        // Arrange
        var durations = new Dictionary<PairState, TimeSpan>
        {
            [PairState.Maintenance] = TimeSpan.FromMinutes(maintenance),
            [PairState.Healthy] = TimeSpan.FromMinutes(healthy)
        };

        // Act
        var bar = new TimelineBar(Ten, Ten.AddHours(1), durations, TimeSpan.FromMinutes(noResult), Outages: 0);

        // Assert
        Assert.Equal(expected, bar.Shown);
    }

    // [R]IGHT: MainDown is the worst problem, Degraded the smallest one
    [Theory]
    [InlineData(new[] { PairState.Degraded, PairState.Recovering }, PairState.Recovering)]
    [InlineData(new[] { PairState.Recovering, PairState.FallbackActive }, PairState.FallbackActive)]
    [InlineData(new[] { PairState.FallbackActive, PairState.MainDown, PairState.Degraded }, PairState.MainDown)]
    public void Shown_IsWorstProblem(PairState[] states, PairState expected)
    {
        // Arrange
        var durations = states.ToDictionary(state => state, _ => TimeSpan.FromSeconds(1));
        durations[PairState.Healthy] = TimeSpan.FromMinutes(59);

        // Act & Assert
        Assert.Equal(expected, new TimelineBar(Ten, Ten.AddHours(1), durations, TimeSpan.Zero, Outages: 0).Shown);
    }

    // [C]ROSS-CHECK: An outage begins when the pair loses its main service. A failed return and the repeated failover after a restart
    // of Warden belong to the same outage. A new outage after the pair was healthy again counts.
    [Fact]
    public void Build_CountsEachOutageOnce()
    {
        // Arrange
        var history = History(
            (0, PairState.Startup, PairState.Degraded),
            (1, PairState.Degraded, PairState.FallbackActive), // 1
            (10, PairState.FallbackActive, PairState.Recovering),
            (12, PairState.Recovering, PairState.FallbackActive),
            (20, PairState.FallbackActive, PairState.Startup),
            (30, PairState.Startup, PairState.FallbackActive),
            (40, PairState.FallbackActive, PairState.Recovering),
            (45, PairState.Recovering, PairState.Healthy),
            (70, PairState.Healthy, PairState.MainDown), // 2
            (80, PairState.MainDown, PairState.Healthy),
            (90, PairState.Healthy, PairState.Maintenance),
            (95, PairState.Maintenance, PairState.Startup),
            (96, PairState.Startup, PairState.MainDown)); // 3

        // Act
        var bars = Timeline.Build(history, isMonitored: true, Ten.AddHours(2), Hours(2));

        // Assert
        Assert.Equal([1, 2], bars.Select(bar => bar.Outages));
    }

    // [B]OUNDARY: A pair that started with an outage, for example because its main service was already down
    [Fact]
    public void Build_CountsOutage_AtFirstStart()
    {
        // Act
        var bars = Timeline.Build(History((5, PairState.Startup, PairState.MainDown)), isMonitored: true, Ten.AddHours(1), Hours(1));

        // Assert
        Assert.Equal(1, Assert.Single(bars).Outages);
    }

    // [E]RROR: If the clock was set back, a change can be older than the one before it. Nothing becomes negative.
    [Fact]
    public void Build_IgnoresTimeThatGoesBackwards()
    {
        // Arrange
        var history = History(
            (30, PairState.Startup, PairState.Healthy),
            (10, PairState.Healthy, PairState.Degraded),
            (40, PairState.Degraded, PairState.Healthy));

        // Act
        var bar = Assert.Single(Timeline.Build(history, isMonitored: true, Ten.AddHours(1), Hours(1)));

        // Assert
        Assert.Equal("Healthy 20, Degraded 30, no result 10, outages 0", Describe(bar));
    }

    // [E]RROR: If the clock was set back in the middle of the history, the times overlap. Every moment is only counted once,
    // so the time without result never becomes negative.
    [Fact]
    public void Build_CountsOverlappingTimeOnce()
    {
        // Arrange
        var history = History(
            (0, PairState.Startup, PairState.Healthy),
            (30, PairState.Healthy, PairState.Degraded),
            (20, PairState.Degraded, PairState.Healthy),
            (40, PairState.Healthy, PairState.Degraded));

        // Act
        var bar = Assert.Single(Timeline.Build(history, isMonitored: true, Ten.AddHours(1), Hours(1)));

        // Assert
        Assert.Equal("Healthy 40, Degraded 20, no result 0, outages 0", Describe(bar));
    }

    // [R]IGHT: The last bar contains the given moment. Minutes and hours begin at full minutes and hours, days at midnight
    // and months on the first day.
    [Theory]
    [InlineData(TimelineScale.Minutes, 3, "2026-12-03 11:57:00Z", "2026-12-03 12:00:00Z")]
    [InlineData(TimelineScale.Hours, 3, "2026-12-03 09:00:00Z", "2026-12-03 12:00:00Z")]
    [InlineData(TimelineScale.Days, 2, "2026-12-02 00:00:00Z", "2026-12-04 00:00:00Z")]
    [InlineData(TimelineScale.Months, 13, "2025-12-01 00:00:00Z", "2027-01-01 00:00:00Z")]
    public void GetBorders_EndWithBarOfLastMoment(TimelineScale scale, int count, string expectedStart, string expectedEnd)
    {
        // Act
        var borders = new TimelineWindow(scale, new DateTimeOffset(2026, 12, 3, 11, 59, 30, TimeSpan.Zero), count).GetBorders(TimeZoneInfo.Utc);

        // Assert
        Assert.Equal(count + 1, borders.Count);
        Assert.Equal((DateTimeOffset.Parse(expectedStart), DateTimeOffset.Parse(expectedEnd)), (borders[0], borders[^1]));
    }

    // [R]IGHT: The default shows an hour of minutes, a day of hours, a month of days and a year of months
    [Theory]
    [InlineData(TimelineScale.Minutes, 60)]
    [InlineData(TimelineScale.Hours, 24)]
    [InlineData(TimelineScale.Days, 30)]
    [InlineData(TimelineScale.Months, 12)]
    public void DefaultCount_CoversTheNextScale(TimelineScale scale, int expected)
    {
        // Act & Assert
        Assert.Equal(expected, TimelineWindow.DefaultCount(scale));
    }

    // [B]OUNDARY: Days begin at midnight of the server's time zone. When the clock is changed, a day has 23 or 25 hours.
    [Theory]
    [InlineData(2026, 3, 29, 23)]
    [InlineData(2026, 10, 25, 25)]
    [InlineData(2026, 12, 3, 24)]
    public void GetBorders_FollowsDaylightSavingTime_ForDays(int year, int month, int day, int expectedHours)
    {
        // Arrange
        var noon = new DateTimeOffset(year, month, day, 12, 0, 0, Europe.GetUtcOffset(new DateTime(year, month, day, 12, 0, 0)));

        // Act
        var borders = new TimelineWindow(TimelineScale.Days, noon, 1).GetBorders(Europe);

        // Assert
        Assert.Equal(new DateTime(year, month, day), TimeZoneInfo.ConvertTime(borders[0], Europe).DateTime);
        Assert.Equal(TimeSpan.FromHours(expectedHours), borders[1] - borders[0]);
    }

    // [B]OUNDARY: An hour always lasts an hour. In autumn, both occurrences of the repeated hour are bars of their own.
    [Theory]
    [InlineData("2026-03-29 01:30:00Z", "2026-03-29 01:00:00Z")] // 3:30 in summer time, after the hour that is skipped
    [InlineData("2026-10-25 00:30:00Z", "2026-10-25 00:00:00Z")] // 2:30 for the first time
    [InlineData("2026-10-25 01:30:00Z", "2026-10-25 01:00:00Z")] // 2:30 for the second time
    public void StartOfBar_KeepsHoursApart_WhenClockIsChanged(string moment, string expected)
    {
        // Act
        var borders = new TimelineWindow(TimelineScale.Hours, DateTimeOffset.Parse(moment), 3).GetBorders(Europe);

        // Assert
        Assert.Equal(DateTimeOffset.Parse(expected), borders[^2]);
        Assert.All(borders.Zip(borders.Skip(1)), pair => Assert.Equal(TimeSpan.FromHours(1), pair.Second - pair.First));
    }

    // [E]RROR: If midnight does not exist, the day begins when the clock jumps. If it occurs twice, the day begins with the first one.
    [Theory]
    [InlineData(3, 29, "2026-03-28 23:00:00Z", 23)]
    [InlineData(10, 25, "2026-10-24 22:00:00Z", 25)]
    public void GetBorders_BeginsDay_WhenMidnightIsChanged(int month, int day, string expectedStart, int expectedHours)
    {
        // Act
        var borders = new TimelineWindow(TimelineScale.Days, new DateTimeOffset(2026, month, day, 12, 0, 0, TimeSpan.Zero), 1).GetBorders(Midnight);

        // Assert
        Assert.Equal(DateTimeOffset.Parse(expectedStart), borders[0]);
        Assert.Equal(TimeSpan.FromHours(expectedHours), borders[1] - borders[0]);
    }

    // [R]IGHT: Moving by months keeps the first day, also across the end of the year
    [Fact]
    public void Move_ByMonths_KeepsFirstDay()
    {
        // Arrange
        var november = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.FromHours(1));

        // Act
        var moved = TimelineWindow.Move(TimelineScale.Months, november, 3, Europe);

        // Assert
        Assert.Equal(new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.FromHours(1)), moved);
    }

    // [R]IGHT: The share of Healthy does not count the maintenance, which is planned, nor the time without result
    [Fact]
    public void Summary_CountsHealthyShare_WithoutMaintenance()
    {
        // Arrange
        var history = History(
            (0, PairState.Startup, PairState.Healthy),
            (54, PairState.Healthy, PairState.FallbackActive),
            (60, PairState.FallbackActive, PairState.Maintenance),
            (90, PairState.Maintenance, PairState.Startup));

        // Act
        var summary = TimelineSummary.Of(Timeline.Build(history, isMonitored: true, Ten.AddHours(2), Hours(2)));

        // Assert
        Assert.Equal((54.0, 6.0, 30.0, 30.0, 1), (summary.Healthy.TotalMinutes, summary.Problems.TotalMinutes, summary.Maintenance.TotalMinutes,
            summary.NoResult.TotalMinutes, summary.Outages));
        Assert.Equal(0.9, summary.HealthyShare!.Value, precision: 10);
    }

    // [B]OUNDARY: Without any result, there is no share
    [Fact]
    public void Summary_HasNoShare_WithoutResult()
    {
        // Act
        var summary = TimelineSummary.Of(Timeline.Build([], isMonitored: true, Ten.AddHours(1), Hours(1)));

        // Assert
        Assert.Null(summary.HealthyShare);
        Assert.Equal(TimeSpan.FromHours(1), summary.NoResult);
    }
}
