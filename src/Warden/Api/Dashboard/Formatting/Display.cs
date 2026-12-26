using System.Globalization;
using Warden.Application.Configuration;

namespace Warden.Api.Dashboard;

/// <summary>
/// Formats times and targets for the dashboard.
/// </summary>
public static class Display
{
    /// <summary>
    /// Returns a short duration like "45 s", "12 min", "3 h 5 min" or "2 days".
    /// </summary>
    public static string Duration(TimeSpan duration)
    {
        if (duration < TimeSpan.FromMinutes(1))
            return $"{Math.Max(0, (int)duration.TotalSeconds)} s";
        if (duration < TimeSpan.FromHours(1))
            return $"{(int)duration.TotalMinutes} min";
        if (duration < TimeSpan.FromDays(2))
            return $"{(int)duration.TotalHours} h {duration.Minutes} min";
        return $"{(int)duration.TotalDays} days";
    }

    /// <summary>
    /// Returns how long ago something happened, or "not yet" if it has not happened.
    /// </summary>
    public static string Ago(DateTimeOffset? time, DateTimeOffset now) => time is { } value ? $"{Duration(now - value)} ago" : "not yet";

    /// <summary>
    /// Returns the time in the time zone of the server, which is also used in the log.
    /// </summary>
    public static string LocalTime(DateTimeOffset time, TimeProvider timeProvider)
        => TimeZoneInfo.ConvertTime(time, timeProvider.LocalTimeZone).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>
    /// Describes a target without its URL, which may contain a password. For example "Container shop-main".
    /// </summary>
    public static string Target(MonitorTargetConfig target) => target.ToDefinition().Id switch
    {
        "None" => "none",
        string id => id
    };

    /// <summary>
    /// Returns the link to the page of a pair. The name is in the query, so it may contain any character.
    /// </summary>
    public static string PairLink(string pairName) => $"pair?name={Uri.EscapeDataString(pairName)}";

    /// <summary>
    /// Returns the address only if it belongs to the dashboard. Otherwise, a link could lead to another website after the sign-in.
    /// </summary>
    public static string LocalUrlOrHome(string? url)
        => url is ['/', ..] && !url.StartsWith("//", StringComparison.Ordinal) && !url.StartsWith("/\\", StringComparison.Ordinal) && !url.Any(char.IsControl)
            ? url
            : "/";
}
