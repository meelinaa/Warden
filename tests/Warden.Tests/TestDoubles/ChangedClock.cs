namespace Warden.Tests.TestDoubles;

/// <summary>
/// A clock that someone changes while Warden is running. As on a real computer, this affects neither the elapsed time nor timers.
/// </summary>
public sealed class ChangedClock(TimeProvider clock) : TimeProvider
{
    public TimeSpan Change { get; set; }

    public override TimeZoneInfo LocalTimeZone => clock.LocalTimeZone;

    public override long TimestampFrequency => clock.TimestampFrequency;

    public override DateTimeOffset GetUtcNow() => clock.GetUtcNow() + Change;

    public override long GetTimestamp() => clock.GetTimestamp();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        => clock.CreateTimer(callback, state, dueTime, period);
}
