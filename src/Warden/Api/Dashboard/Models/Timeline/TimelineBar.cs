using Warden.Domain.StateMachine;

namespace Warden.Api.Dashboard;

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
