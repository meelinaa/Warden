using System.Globalization;
using Warden.Application.Storage;

namespace Warden.Api.Dashboard;

/// <summary>
/// Knows which time the timeline shows, computes its bars and describes them. All times are in the time zone of the server.
/// </summary>
public sealed class TimelineViewModel(TimeProvider timeProvider)
{
    private IReadOnlyList<HistoryEntry> _changes = [];
    private bool _isMonitored;
    private DateTimeOffset _now;
    private IReadOnlyList<DateTimeOffset> _borders = [];
    private DateTimeOffset? _last; // Null: the last bar contains now, so the timeline moves on.
    private int? _count; // Null: the default number of bars
    private TimelineScale? _zoomedFrom; // The scale of the bar that was clicked. Earlier and later then show the whole bar before or after it.

    /// <summary>
    /// How much time one bar covers.
    /// </summary>
    public TimelineScale Scale { get; private set; } = TimelineScale.Hours;

    public IReadOnlyList<TimelineBar> Bars { get; private set; } = [];

    public TimelineSummary Summary { get; private set; } = TimelineSummary.Of([]);

    /// <summary>
    /// True if the timeline moves on with the time.
    /// </summary>
    public bool IsLive => _last is null;

    /// <summary>
    /// True if a bar can be shown in smaller bars.
    /// </summary>
    public bool CanZoom => Scale != TimelineScale.Minutes;

    /// <summary>
    /// The states that occur in the time that is shown.
    /// </summary>
    public IEnumerable<StateInfo> ShownStates => StateInfo.All.Where(info => Bars.Any(bar => bar.Get(info.State) > TimeSpan.Zero));

    public bool HasTimeWithoutResult => Bars.Any(bar => bar.NoResult > TimeSpan.Zero);

    /// <summary>
    /// The share of the time without problems, for example "99.5 %". Null if there is no result of a check.
    /// </summary>
    public string? HealthyShare => Summary.HealthyShare is { } share ? Percent(share) : null;

    /// <summary>
    /// The time from the first to the last bar.
    /// </summary>
    public string Range
    {
        get
        {
            DateTimeOffset first = ToLocal(_borders[0]);
            DateTimeOffset lastStart = ToLocal(_borders[^2]);
            DateTimeOffset end = ToLocal(_borders[^1]);
            return Scale switch
            {
                TimelineScale.Minutes or TimelineScale.Hours => $"{Format(first, "ddd d MMM, HH:mm")} – {(IsLive ? "now" : Format(end, "ddd d MMM, HH:mm"))}",
                TimelineScale.Days => $"{Format(first, "d MMM yyyy")} – {Format(lastStart, "d MMM yyyy")}",
                _ => $"{Format(first, "MMM yyyy")} – {Format(lastStart, "MMM yyyy")}"
            };
        }
    }

    private TimeZoneInfo Zone => timeProvider.LocalTimeZone;

    /// <summary>
    /// Has to be called before the first use, and again as soon as something has changed.
    /// </summary>
    /// <param name="changes">The history of the pair, beginning with the newest change.</param>
    /// <param name="isMonitored">False if Warden does not monitor the pair now. Then, there is no result after its last change.</param>
    public void Update(IReadOnlyList<HistoryEntry> changes, bool isMonitored, DateTimeOffset now)
    {
        (_changes, _isMonitored, _now) = (changes, isMonitored, now);
        Build();
    }

    public void Show(TimelineScale scale) => Show(scale, last: null, count: null, zoomedFrom: null);

    public void ShowNow() => Show(Scale);

    /// <summary>
    /// Shows the same number of bars before the current ones. After a zoom, it shows the whole bar before, for example the previous month.
    /// </summary>
    public void ShowEarlier()
    {
        if (_zoomedFrom is { } bigger)
            ShowBar(bigger, TimelineWindow.Move(bigger, TimelineWindow.StartOfBar(bigger, _borders[0], Zone), -1, Zone));
        else
            Show(Scale, _borders[0] - TimeSpan.FromTicks(1), _count, zoomedFrom: null);
    }

    /// <summary>
    /// Shows the same number of bars after the current ones, or after a zoom the whole bar after it. Once they reach now,
    /// the timeline moves on with the time again.
    /// </summary>
    public void ShowLater()
    {
        if (_zoomedFrom is { } bigger)
        {
            DateTimeOffset next = TimelineWindow.Move(bigger, TimelineWindow.StartOfBar(bigger, _borders[0], Zone), 1, Zone);
            if (next > _now)
                ShowNow();
            else
                ShowBar(bigger, next);
            return;
        }

        DateTimeOffset last = TimelineWindow.Move(Scale, _borders[^2], _borders.Count - 1, Zone);
        Show(Scale, last >= TimelineWindow.StartOfBar(Scale, _now, Zone) ? null : last, _count, zoomedFrom: null);
    }

    public void ZoomInto(TimelineBar bar) => ShowBar(Scale, bar.Start);

    /// <summary>
    /// Returns the time of a bar, for example "Thu 3 Dec, 12:00–13:00".
    /// </summary>
    public string GetTitle(TimelineBar bar)
    {
        DateTimeOffset start = ToLocal(bar.Start);
        return Scale switch
        {
            TimelineScale.Minutes => Format(start, "ddd d MMM, HH:mm"),
            TimelineScale.Hours => $"{Format(start, "ddd d MMM, HH:mm")}–{Format(ToLocal(bar.End), "HH:mm")}",
            TimelineScale.Days => Format(start, "dddd d MMMM yyyy"),
            _ => Format(start, "MMMM yyyy")
        };
    }

    /// <summary>
    /// Describes a bar for screen readers, because they cannot see its color.
    /// </summary>
    public string Describe(TimelineBar bar)
    {
        if (bar.IsFuture)
            return $"{GetTitle(bar)}: not yet";

        IEnumerable<string> parts = StateInfo.All.Where(info => bar.Get(info.State) > TimeSpan.Zero)
            .Select(info => $"{info.State} {Display.Duration(bar.Get(info.State))}");
        if (bar.NoResult > TimeSpan.Zero)
            parts = parts.Append($"no result {Display.Duration(bar.NoResult)}");
        if (bar.Outages > 0)
            parts = parts.Append(DescribeOutages(bar));

        return $"{GetTitle(bar)}: {string.Join(", ", parts)}";
    }

    public static string DescribeOutages(TimelineBar bar) => bar.Outages == 1 ? "1 outage began" : $"{bar.Outages} outages began";

    /// <summary>
    /// Returns the label below a bar. Not every bar has one, so the labels do not overlap.
    /// </summary>
    public string? GetAxisLabel(int index)
    {
        int step = Scale switch
        {
            TimelineScale.Minutes => 10,
            TimelineScale.Hours => 3,
            TimelineScale.Days => 5,
            _ => Bars.Count > 12 ? 3 : 1
        };
        if (index % step != 0)
            return null;

        DateTimeOffset start = ToLocal(Bars[index].Start);
        return Scale switch
        {
            TimelineScale.Minutes or TimelineScale.Hours => Format(start, "HH:mm"),
            TimelineScale.Days => Format(start, "d MMM"),
            _ => Format(start, "MMM")
        };
    }

    /// <summary>
    /// Shows the time of a bar in bars of the next smaller scale, for example the hours of a day. A day can have 23 or 25 hours,
    /// and a month 28 to 31 days.
    /// </summary>
    private void ShowBar(TimelineScale scale, DateTimeOffset start)
    {
        TimelineScale smaller = scale - 1;
        DateTimeOffset end = TimelineWindow.Move(scale, start, 1, Zone);
        int count = 0;
        for (DateTimeOffset bar = start; bar < end; bar = TimelineWindow.Move(smaller, bar, 1, Zone))
            count++;

        Show(smaller, end - TimeSpan.FromTicks(1), count, zoomedFrom: scale);
    }

    private void Show(TimelineScale scale, DateTimeOffset? last, int? count, TimelineScale? zoomedFrom)
    {
        (Scale, _last, _count, _zoomedFrom) = (scale, last, count, zoomedFrom);
        Build();
    }

    private void Build()
    {
        _borders = new TimelineWindow(Scale, _last ?? _now, _count ?? TimelineWindow.DefaultCount(Scale)).GetBorders(Zone);
        Bars = Timeline.Build(_changes, _isMonitored, _now, _borders);
        Summary = TimelineSummary.Of(Bars);
    }

    private DateTimeOffset ToLocal(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time, Zone);

    /// <summary>
    /// Rounds down, so a single failed check never shows 100 %.
    /// </summary>
    private static string Percent(double share)
        => share >= 1 ? "100 %" : $"{(Math.Floor(share * 1000) / 10).ToString("0.0", CultureInfo.InvariantCulture)} %";

    private static string Format(DateTimeOffset time, string format) => time.ToString(format, CultureInfo.InvariantCulture);
}
