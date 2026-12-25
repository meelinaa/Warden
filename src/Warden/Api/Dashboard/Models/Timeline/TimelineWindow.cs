namespace Warden.Api.Dashboard;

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
