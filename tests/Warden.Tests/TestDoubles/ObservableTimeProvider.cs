using Microsoft.Extensions.Time.Testing;

namespace Warden.Tests.TestDoubles;

/// <summary>
/// Fake clock that also counts how often something has begun to wait.
/// If work runs in the background, a test must not move the clock before the wait has begun.
/// </summary>
public sealed class ObservableTimeProvider(DateTimeOffset start) : FakeTimeProvider(start)
{
    private int _waits;

    public int Waits => Volatile.Read(ref _waits);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        Interlocked.Increment(ref _waits);
        return timer;
    }
}
