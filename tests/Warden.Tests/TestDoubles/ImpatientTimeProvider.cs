namespace Warden.Tests.TestDoubles;

/// <summary>
/// Clock that skips short pauses, for example between two attempts. Longer time limits take as long as usual.
/// </summary>
public sealed class ImpatientTimeProvider : TimeProvider
{
    private static readonly TimeSpan ShortPause = TimeSpan.FromSeconds(10);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        => base.CreateTimer(callback, state, dueTime > ShortPause ? dueTime : TimeSpan.Zero, period);
}
