using Warden.Domain.StateMachine;

namespace Warden.Api.Dashboard;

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
