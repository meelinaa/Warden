using Warden.Application.Storage;
using Warden.Domain.StateMachine;

namespace Warden.Api.Dashboard;

/// <summary>
/// How much time one bar of the timeline covers.
/// </summary>
public enum TimelineScale
{
    Minutes,
    Hours,
    Days,
    Months
}

/// <summary>
/// One bar of the timeline: how long the pair was in each state during its time.
/// </summary>
/// <param name="Start">The first moment of the bar.</param>
/// <param name="End">The first moment after the bar. The current bar ends in the future.</param>
/// <param name="Durations">How long the pair was in each state until now. Startup is missing, because there was no result of a check.</param>
/// <param name="NoResult">How long there was no result: Warden was stopped or had not checked the pair yet, or the change is too old for the history.</param>
/// <param name="Outages">How many outages began during this time.</param>
public sealed record TimelineBar(DateTimeOffset Start, DateTimeOffset End, IReadOnlyDictionary<PairState, TimeSpan> Durations, TimeSpan NoResult, int Outages)
{
    /// <summary>
    /// The states that need attention, beginning with the worst one.
    /// </summary>
    private static readonly PairState[] Problems = [PairState.MainDown, PairState.FallbackActive, PairState.Recovering, PairState.Degraded];

    /// <summary>
    /// The state that colors the bar: the worst problem, so even a short outage stays visible. Without problems, the state that lasted
    /// longest. Null if there was mostly no result, or if the bar is in the future.
    /// </summary>
    public PairState? Shown
    {
        get
        {
            foreach (PairState problem in Problems)
            {
                if (Durations.ContainsKey(problem))
                    return problem;
            }

            KeyValuePair<PairState, TimeSpan>[] longest = [.. Durations.OrderByDescending(duration => duration.Value).Take(1)];
            return longest is [var state] && state.Value >= NoResult ? state.Key : null;
        }
    }

    /// <summary>
    /// How long there was a result of a check.
    /// </summary>
    public TimeSpan Checked => Durations.Values.Aggregate(TimeSpan.Zero, (sum, duration) => sum + duration);

    /// <summary>
    /// True if the bar has not begun yet.
    /// </summary>
    public bool IsFuture => Checked == TimeSpan.Zero && NoResult == TimeSpan.Zero;

    /// <summary>
    /// Returns how long the pair was in this state.
    /// </summary>
    public TimeSpan Get(PairState state) => Durations.GetValueOrDefault(state);
}

/// <summary>
/// The time that the timeline shows. It is divided into bars of the same scale. Days and months begin at midnight in the time zone of the
/// server, like the times in the log. Minutes and hours always last as long, also when the clock is changed for daylight saving time.
/// </summary>
/// <param name="Last">A moment in the last bar, for example now.</param>
/// <param name="Count">How many bars there are.</param>
public sealed record TimelineWindow(TimelineScale Scale, DateTimeOffset Last, int Count)
{
    /// <summary>
    /// Returns how many bars are shown at first: an hour of minutes, a day of hours, a month of days or a year of months.
    /// </summary>
    public static int DefaultCount(TimelineScale scale) => scale switch
    {
        TimelineScale.Minutes => 60,
        TimelineScale.Hours => 24,
        TimelineScale.Days => 30,
        _ => 12
    };

    /// <summary>
    /// Returns the borders of the bars: the start of every bar, followed by the end of the last one.
    /// </summary>
    public IReadOnlyList<DateTimeOffset> GetBorders(TimeZoneInfo zone)
    {
        DateTimeOffset lastStart = StartOfBar(Scale, Last, zone);
        DateTimeOffset[] borders = new DateTimeOffset[Count + 1];
        for (int index = 0; index <= Count; index++)
            borders[index] = Move(Scale, lastStart, index - Count + 1, zone);

        return borders;
    }

    /// <summary>
    /// Returns the start of the bar that contains this moment.
    /// </summary>
    public static DateTimeOffset StartOfBar(TimelineScale scale, DateTimeOffset moment, TimeZoneInfo zone)
    {
        DateTimeOffset local = TimeZoneInfo.ConvertTime(moment, zone);
        return scale switch
        {
            // Only the part after the start is taken away, so the offset stays the same, even in the hour that is repeated in autumn.
            TimelineScale.Minutes => moment - TimeSpan.FromTicks(local.Ticks % TimeSpan.TicksPerMinute),
            TimelineScale.Hours => moment - TimeSpan.FromTicks(local.Ticks % TimeSpan.TicksPerHour),
            TimelineScale.Days => AtLocalTime(local.Date, zone),
            _ => AtLocalTime(new DateTime(local.Year, local.Month, 1), zone)
        };
    }

    /// <summary>
    /// Returns the start of the bar that is this number of bars later, or earlier if it is negative. The start has to be the start of a bar.
    /// </summary>
    public static DateTimeOffset Move(TimelineScale scale, DateTimeOffset start, int bars, TimeZoneInfo zone) => scale switch
    {
        TimelineScale.Minutes => start.AddMinutes(bars),
        TimelineScale.Hours => start.AddHours(bars),
        TimelineScale.Days => AtLocalTime(TimeZoneInfo.ConvertTime(start, zone).Date.AddDays(bars), zone),
        _ => AtLocalTime(TimeZoneInfo.ConvertTime(start, zone).Date.AddMonths(bars), zone)
    };

    /// <summary>
    /// Returns the moment of a local time. A time that does not exist, because the clock is set forward, belongs to the new offset.
    /// A time that occurs twice, because the clock is set back, is its first occurrence.
    /// </summary>
    private static DateTimeOffset AtLocalTime(DateTime localTime, TimeZoneInfo zone)
    {
        DateTime time = DateTime.SpecifyKind(localTime, DateTimeKind.Unspecified);
        if (zone.IsAmbiguousTime(time))
            return new DateTimeOffset(time, zone.GetAmbiguousTimeOffsets(time).Max());

        if (zone.IsInvalidTime(time))
        {
            // The clock jumps over this time. The day or month begins when it jumps, which is the same moment with the old offset.
            TimeSpan before = zone.GetUtcOffset(time.AddHours(-12));
            return new DateTimeOffset(time, before);
        }

        return new DateTimeOffset(time, zone.GetUtcOffset(time));
    }
}

/// <summary>
/// What all bars of the timeline show together.
/// </summary>
/// <param name="Problems">How long the pair was Degraded, FallbackActive, MainDown or Recovering.</param>
public sealed record TimelineSummary(TimeSpan Healthy, TimeSpan Problems, TimeSpan Maintenance, TimeSpan NoResult, int Outages)
{
    public static TimelineSummary Of(IEnumerable<TimelineBar> bars)
    {
        TimelineBar[] all = [.. bars];
        return new TimelineSummary(
            Sum(all, bar => bar.Get(PairState.Healthy)),
            Sum(all, bar => bar.Checked - bar.Get(PairState.Healthy) - bar.Get(PairState.Maintenance)),
            Sum(all, bar => bar.Get(PairState.Maintenance)),
            Sum(all, bar => bar.NoResult),
            all.Sum(bar => bar.Outages));
    }

    /// <summary>
    /// The share of Healthy in the time with a result, without the maintenance. Null if there is no such time.
    /// </summary>
    public double? HealthyShare => Healthy + Problems > TimeSpan.Zero ? Healthy / (Healthy + Problems) : null;

    private static TimeSpan Sum(TimelineBar[] bars, Func<TimelineBar, TimeSpan> get) => bars.Aggregate(TimeSpan.Zero, (sum, bar) => sum + get(bar));
}

/// <summary>
/// Computes the bars of the timeline from the history of a pair.
/// </summary>
public static class Timeline
{
    /// <summary>
    /// Returns a bar for every time between two borders.
    /// </summary>
    /// <param name="newestFirst">The changes of the pair, beginning with the newest one, like the history returns them.</param>
    /// <param name="isMonitored">False if Warden does not monitor the pair now. Then, there is no result after the last change.</param>
    /// <param name="borders">The start of every bar, followed by the end of the last one.</param>
    public static IReadOnlyList<TimelineBar> Build(IReadOnlyList<HistoryEntry> newestFirst, bool isMonitored, DateTimeOffset now, IReadOnlyList<DateTimeOffset> borders)
    {
        HistoryEntry[] changes = [.. newestFirst.Reverse()];
        Segment[] segments = [.. GetSegments(changes, isMonitored, now)];
        int[] outages = CountOutages(changes, borders);

        TimelineBar[] bars = new TimelineBar[borders.Count - 1];
        for (int index = 0; index < bars.Length; index++)
        {
            DateTimeOffset start = borders[index];
            DateTimeOffset end = borders[index + 1];
            DateTimeOffset until = end < now ? end : now;
            Dictionary<PairState, TimeSpan> durations = [];
            TimeSpan elapsed = until > start ? until - start : TimeSpan.Zero;

            foreach (Segment segment in segments)
            {
                TimeSpan overlap = (segment.End < until ? segment.End : until) - (segment.Start > start ? segment.Start : start);
                if (overlap > TimeSpan.Zero && segment.State is { } state)
                    durations[state] = durations.GetValueOrDefault(state) + overlap;
            }

            TimeSpan withResult = durations.Values.Aggregate(TimeSpan.Zero, (sum, duration) => sum + duration);
            bars[index] = new TimelineBar(start, end, durations, elapsed - withResult, outages[index]);
        }

        return bars;
    }

    /// <summary>
    /// Returns the time between two changes with the state after the first one. Startup has no result, so it is left out.
    /// If the clock was set back, a change can be older than the one before it. Every moment is only counted once, for the first state in it.
    /// </summary>
    private static IEnumerable<Segment> GetSegments(HistoryEntry[] changes, bool isMonitored, DateTimeOffset now)
    {
        DateTimeOffset countedUntil = DateTimeOffset.MinValue;
        for (int index = 0; index < changes.Length; index++)
        {
            HistoryEntry change = changes[index];
            DateTimeOffset start = change.Time > countedUntil ? change.Time : countedUntil;
            DateTimeOffset end = index + 1 < changes.Length ? changes[index + 1].Time : isMonitored ? now : change.Time;
            if (end <= start)
                continue;

            countedUntil = end;
            if (change.To != PairState.Startup)
                yield return new Segment(start, end, change.To);
        }
    }

    /// <summary>
    /// An outage begins when the pair loses its main service. A failed return to the main service and the repeated failover
    /// after a restart of Warden belong to the outage that is already known.
    /// </summary>
    private static int[] CountOutages(HistoryEntry[] changes, IReadOnlyList<DateTimeOffset> borders)
    {
        int[] outages = new int[borders.Count - 1];
        PairState? lastResult = null; // Warden was stopped in between, so Startup does not count.

        foreach (HistoryEntry change in changes)
        {
            PairState? before = change.From == PairState.Startup ? lastResult : change.From;
            bool beginsOutage = IsOutage(change.To) && before is not (PairState.FallbackActive or PairState.MainDown or PairState.Recovering);
            if (beginsOutage && FindBar(borders, change.Time) is { } bar)
                outages[bar]++;

            if (change.To != PairState.Startup)
                lastResult = change.To;
        }

        return outages;
    }

    private static bool IsOutage(PairState state) => state is PairState.FallbackActive or PairState.MainDown;

    private static int? FindBar(IReadOnlyList<DateTimeOffset> borders, DateTimeOffset time)
    {
        for (int index = 0; index < borders.Count - 1; index++)
        {
            if (time >= borders[index] && time < borders[index + 1])
                return index;
        }

        return null;
    }

    private sealed record Segment(DateTimeOffset Start, DateTimeOffset End, PairState State);
}
