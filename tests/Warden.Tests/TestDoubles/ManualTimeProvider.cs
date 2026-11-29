namespace Warden.Tests.TestDoubles;

/// <summary>
/// Clock that only moves when a test moves it, so pauses can be tested without waiting.
/// </summary>
public sealed class ManualTimeProvider : TimeProvider
{
    private long _ticks;

    public TimeSpan Elapsed => TimeSpan.FromTicks(_ticks);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _ticks;

    public void Advance(TimeSpan time) => _ticks += time.Ticks;
}
