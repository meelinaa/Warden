using Warden.Application.Storage;
using Warden.Domain.StateMachine;

namespace Warden.Api.Dashboard;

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
